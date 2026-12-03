using System.Net;
using System.Net.Sockets;

var probe = new TcpListener(IPAddress.Loopback, 0);
probe.Start();
int port = ((IPEndPoint)probe.LocalEndpoint).Port;
probe.Stop();

// Clients that keep connecting, like clients that retry until a server is up.
for (int i = 0; i < 2; i++)
{
    new Thread(() =>
    {
        while (true)
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try { client.Connect(IPAddress.Loopback, port); }
            catch (SocketException) { } // refused: nothing listens yet
        }
    }) { IsBackground = true }.Start();
}
Thread.Sleep(100);

var listener = new HttpListener();
listener.Prefixes.Add($"http://127.0.0.1:{port}/");
listener.Start(); // throws ArgumentNullException
Console.WriteLine($"Listening on port {port}.");
