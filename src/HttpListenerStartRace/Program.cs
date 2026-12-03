// Repro: on Linux and macOS, HttpListener.Start() fails, or the process ends, when a client
// connects while the listener starts. See README.md.
//
//   start  One Start() in a fresh process while clients connect to its port.
//          The ArgumentNullException comes out of Start().
//   loop   Start() and Close() on fresh ports in a loop while clients connect, catching that
//          exception, until the process ends from the same exception on a thread-pool thread
//          (or until --seconds have passed).
//
// Options: --clients <n>  client threads that connect all the time (default 2)
//          --seconds <n>  how long the loop runs at most (default 300)

using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

internal static class Program
{
    private static int s_targetPort;     // the port the client threads connect to; 0 = none
    private static long s_connectAttempts;
    private static long s_connected;
    private static long s_starts;
    private static long s_startThrew;

    private static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0] : "start";
        int clients = IntOption(args, "--clients", 2);
        Console.WriteLine($"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, " +
                          $"{RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} CPUs, {clients} client threads");

        switch (mode)
        {
            case "start": return StartOnce(clients);
            case "loop": return StartInALoop(clients, IntOption(args, "--seconds", 300));
            default:
                Console.WriteLine("usage: HttpListenerStartRace [start|loop] [--clients <n>] [--seconds <n>]");
                return 2;
        }
    }

    // A fresh process starts one listener while clients connect to its port.
    private static int StartOnce(int clients)
    {
        int port = FreePort();
        Volatile.Write(ref s_targetPort, port);
        StartClients(clients);
        while (Interlocked.Read(ref s_connectAttempts) < 100)
            Thread.Sleep(1); // the clients are connecting (and are refused: nothing listens yet)

        HttpListener listener = NewListener(port);
        try
        {
            listener.Start();
        }
        catch (ArgumentNullException e)
        {
            Console.WriteLine($"HttpListener.Start() threw {e}");
            Console.WriteLine();

            // The socket of the listener that failed still holds the port, so starting again
            // right away fails too, until the GC has finalized that socket.
            TryStart(port, "A new listener on the port, started right after");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            TryStart(port, "A new listener on the port, started after GC.Collect() and GC.WaitForPendingFinalizers()");
            return 1;
        }

        Console.WriteLine($"HttpListener.Start() returned; listening on port {port} " +
                          $"({Interlocked.Read(ref s_connected)} connections so far).");
        listener.Close();
        return 0;
    }

    // Starts and closes listeners on fresh ports while clients connect, catching the
    // ArgumentNullException out of Start(). The same exception also comes on a thread-pool
    // thread, where nothing can catch it, and ends the process.
    private static int StartInALoop(int clients, int seconds)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Console.WriteLine($"Unhandled {e.ExceptionObject.GetType().Name} after {Interlocked.Read(ref s_starts)} starts " +
                              $"({Interlocked.Read(ref s_startThrew)} of them threw it out of Start()); the process ends.");
        StartClients(clients);

        var time = Stopwatch.StartNew();
        TimeSpan nextReport = TimeSpan.FromSeconds(10);
        long portTaken = 0;
        while (time.Elapsed.TotalSeconds < seconds)
        {
            int port = FreePort();
            Volatile.Write(ref s_targetPort, port);
            HttpListener listener = NewListener(port);
            Interlocked.Increment(ref s_starts);
            try
            {
                listener.Start();
                listener.Close();
            }
            catch (ArgumentNullException)
            {
                Interlocked.Increment(ref s_startThrew); // the listener that failed keeps its port; the next start takes another one
            }
            catch (HttpListenerException)
            {
                portTaken++; // the free port was taken in the meantime (by a client's outgoing connection, say)
            }
            Volatile.Write(ref s_targetPort, 0);

            if (time.Elapsed >= nextReport)
            {
                Console.WriteLine($"{time.Elapsed.TotalSeconds,4:F0} s: {Interlocked.Read(ref s_starts)} starts, " +
                                  $"{Interlocked.Read(ref s_startThrew)} threw ArgumentNullException, {portTaken} port taken");
                nextReport += TimeSpan.FromSeconds(10);
            }
        }

        Console.WriteLine($"The process is still running after {seconds} s: {Interlocked.Read(ref s_starts)} starts, " +
                          $"{Interlocked.Read(ref s_startThrew)} threw ArgumentNullException out of Start().");
        return Interlocked.Read(ref s_startThrew) > 0 ? 1 : 0;
    }

    // Threads that connect to s_targetPort all the time, like clients that retry until a server is up.
    private static void StartClients(int count)
    {
        for (int i = 0; i < count; i++)
        {
            new Thread(() =>
            {
                while (true)
                {
                    int port = Volatile.Read(ref s_targetPort);
                    if (port == 0)
                    {
                        Thread.Yield();
                        continue;
                    }

                    using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    socket.LingerState = new LingerOption(true, 0); // reset on close: no TIME_WAIT pile-up
                    try
                    {
                        socket.Connect(IPAddress.Loopback, port);
                        Interlocked.Increment(ref s_connected);
                    }
                    catch (SocketException)
                    {
                        // refused: nothing listens on the port (yet)
                    }
                    Interlocked.Increment(ref s_connectAttempts);
                }
            }) { IsBackground = true, Name = $"client {i + 1}" }.Start();
        }
    }

    private static void TryStart(int port, string what)
    {
        HttpListener listener = NewListener(port);
        try
        {
            listener.Start();
            Console.WriteLine($"{what}: started.");
            listener.Close();
        }
        catch (Exception e)
        {
            Console.WriteLine($"{what}: {e.GetType().Name}: {e.Message}");
        }
    }

    private static HttpListener NewListener(int port)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        return listener;
    }

    private static int FreePort()
    {
        while (true)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                probe.Start();
                return ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            catch (SocketException)
            {
                // listen() can fail with "address in use" when the port it got is the local port
                // of one of the clients' outgoing connections: take another one
            }
            finally
            {
                probe.Stop();
            }
        }
    }

    private static int IntOption(string[] args, string name, int defaultValue)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? int.Parse(args[i + 1]) : defaultValue;
    }
}
