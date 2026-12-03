# HttpListener start race on Linux and macOS

*One of the repros in [dotnet-bug-repros](https://github.com/Bineroflux/dotnet-bug-repros), one per
branch:* `git clone -b httplistener-start-race https://github.com/Bineroflux/dotnet-bug-repros`

A repro for a bug in .NET's managed `HttpListener`, the implementation used on Linux and macOS
(`src/libraries/System.Net.HttpListener/src/System/Net/Managed` in dotnet/runtime). When a client
connects while `HttpListener.Start()` runs:

- `Start()` throws `ArgumentNullException: Value cannot be null. (Parameter 'obj')`, and the socket
  of the failed attempt keeps the port until the GC finalizes it; or, less often,
- the same exception is thrown on a thread-pool thread, where nothing can catch it, and the process
  ends with SIGABRT (exit code 134), although `Start()` returned normally.

Clients that connect while a server starts are common: health checks, load balancers, clients that
retry until the server is up.

Upstream report: [dotnet/runtime#138693](https://github.com/dotnet/runtime/issues/138693). An earlier
report, [dotnet/runtime#28658](https://github.com/dotnet/runtime/issues/28658), was closed in 2019
without a fix and is locked.

## Cause

`HttpEndPointListener`'s constructor starts the first `Accept` before it sets
`_unregisteredConnections`
([HttpEndPointListener.cs, lines 62-74 in main](https://github.com/dotnet/runtime/blob/2ddb3e7d43cadc7dfe4b4f687a1c0fe20f7dcff5/src/libraries/System.Net.HttpListener/src/System/Net/Managed/HttpEndPointListener.cs#L62-L74)):

```csharp
_socket.Bind(_endpoint);
_socket.Listen(500);

SocketAsyncEventArgs args = new SocketAsyncEventArgs();
args.UserToken = this;
args.Completed += OnAccept;
Accept(args);                                               // (1)

_prefixes = new Dictionary<ListenerPrefix, HttpListener>();
_unregisteredConnections = new HashSet<HttpConnection>();   // (2)
```

- A connection is already queued at (1): `AcceptAsync` completes synchronously, `Accept` calls
  `ProcessAccept`, and its `lock (_unregisteredConnections)`
  ([line 132](https://github.com/dotnet/runtime/blob/2ddb3e7d43cadc7dfe4b4f687a1c0fe20f7dcff5/src/libraries/System.Net.HttpListener/src/System/Net/Managed/HttpEndPointListener.cs#L132))
  throws, out of the constructor and `Start()`.
- `AcceptAsync` is pending at (1) and a connection completes it before (2) has run: `OnAccept` calls
  `ProcessAccept` on a thread-pool thread, which throws the same exception there.

The fix is to set the two fields before the first `Accept`. [fix-check](fix-check) checks that
change against the shipped binary.

## Requirements

- Linux; tested on Ubuntu 24.04 (WSL2), x64. macOS runs the same managed code but was not tested.
- .NET SDK 10 or 11. The project targets `net11.0` and `net10.0` (LTS).
- `taskset` and `prlimit` (util-linux) for the commands that pin CPUs or count runs.

## 1. The smallest repro: `repro.cs`

A file-based program (.NET 10 SDK or later): it starts two threads that keep connecting to a free
port, then starts an `HttpListener` on that port.

```sh
dotnet run repro.cs
```

Expected (what the build of `repro.cs` prints on the runtime copy with the fix, see
[fix-check](#checking-the-fix-fix-check)):

```
Listening on port 46393.
```

Actual (10 of 10 runs):

```
Unhandled exception. System.ArgumentNullException: Value cannot be null. (Parameter 'obj')
   at System.ArgumentNullException.Throw(String paramName)
   at System.Threading.Monitor.Enter(Object obj)
   at System.Net.HttpEndPointListener.ProcessAccept(SocketAsyncEventArgs args)
   at System.Net.HttpEndPointListener.Accept(SocketAsyncEventArgs e)
   at System.Net.HttpEndPointListener..ctor(HttpListener listener, IPAddress addr, Int32 port, Boolean secure)
   at System.Net.HttpEndPointManager.GetEPListener(String host, Int32 port, HttpListener listener, Boolean secure)
   at System.Net.HttpEndPointManager.AddPrefixInternal(String p, HttpListener listener)
   at System.Net.HttpEndPointManager.AddListener(HttpListener listener)
   at System.Net.HttpListener.Start()
   at Program.<Main>$(String[] args) in .../repro.cs:line 26
```

## 2. Both forms: `src/HttpListenerStartRace`

```sh
dotnet build src/HttpListenerStartRace -c Release
cd src/HttpListenerStartRace/bin/Release/net11.0     # or net10.0
```

### `start`: the exception out of `Start()`

One `Start()` in a fresh process while two threads connect to its port.

```sh
dotnet HttpListenerStartRace.dll start
```

Expected: `HttpListener.Start() returned; listening on port 34999 (...)`, exit code 0.

Actual (exit code 1):

```
.NET 11.0.0, Ubuntu 24.04.5 LTS, X64, 2 CPUs, 2 client threads
HttpListener.Start() threw System.ArgumentNullException: Value cannot be null. (Parameter 'obj')
   at System.ArgumentNullException.Throw(String paramName)
   at System.Threading.Monitor.Enter(Object obj)
   at System.Net.HttpEndPointListener.ProcessAccept(SocketAsyncEventArgs args)
   at System.Net.HttpEndPointListener.Accept(SocketAsyncEventArgs e)
   at System.Net.HttpEndPointListener..ctor(HttpListener listener, IPAddress addr, Int32 port, Boolean secure)
   at System.Net.HttpEndPointManager.GetEPListener(String host, Int32 port, HttpListener listener, Boolean secure)
   at System.Net.HttpEndPointManager.AddPrefixInternal(String p, HttpListener listener)
   at System.Net.HttpEndPointManager.AddListener(HttpListener listener)
   at System.Net.HttpListener.Start()
   at Program.StartOnce(Int32 clients) in /repro/Program.cs:line 57

A new listener on the port, started right after: HttpListenerException: Address already in use
A new listener on the port, started after GC.Collect() and GC.WaitForPendingFinalizers(): started.
```

### `loop`: the exception on a thread-pool thread

Starts and closes listeners on fresh ports in a loop while two threads connect, and catches the
exception out of `Start()`, until the process ends (at most `--seconds`, default 300). This form
needs the starting thread to be preempted right after the first accept went pending, so the process
is pinned to two CPUs that also run three busy loops:

```sh
for i in 1 2 3; do taskset -c 0,1 sh -c 'while :; do :; done' & done
taskset -c 0,1 dotnet HttpListenerStartRace.dll loop
kill %1 %2 %3
```

Expected: `The process is still running after 300 s: ...`.

Actual (exit code 134):

```
.NET 11.0.0, Ubuntu 24.04.5 LTS, X64, 2 CPUs, 2 client threads
  10 s: 25656 starts, 10 threw ArgumentNullException, 1 port taken
Unhandled ArgumentNullException after 26721 starts (10 of them threw it out of Start()); the process ends.
Unhandled exception. System.ArgumentNullException: Value cannot be null. (Parameter 'obj')
   at System.ArgumentNullException.Throw(String paramName)
   at System.Threading.Monitor.Enter(Object obj)
   at System.Net.HttpEndPointListener.ProcessAccept(SocketAsyncEventArgs args)
   at System.Net.HttpEndPointListener.OnAccept(Object sender, SocketAsyncEventArgs e)
   at System.Net.Sockets.SocketAsyncEventArgs.OnCompletedInternal()
   at System.Threading.ExecutionContext.RunInternal(ExecutionContext executionContext, ContextCallback callback, Object state)
--- End of stack trace from previous location ---
   at System.Threading.ExecutionContext.RunInternal(ExecutionContext executionContext, ContextCallback callback, Object state)
   at System.Threading.ThreadPoolWorkQueue.Dispatch()
   at System.Threading.PortableThreadPool.WorkerThread.WorkerDoWork(PortableThreadPool threadPoolInstance)
   at System.Threading.PortableThreadPool.WorkerThread.WorkerThreadStart()
   at System.Threading.Thread.StartCallback(Thread* pThread)
```

"port taken" counts starts that failed with `HttpListenerException` (address in use) because the
free port was taken between choosing it and starting; the clients' own outgoing connections use
ephemeral ports too. It is not part of the bug.

Options: `--clients <n>` (default 2), `--seconds <n>` (default 300).

## Counting runs

[scripts/count.sh](scripts/count.sh) runs the repro in fresh processes, pinned to the CPUs in `CPUS`
(default `0,1`) with `BUSY` busy loops on them (default 0), without core dumps, and counts the exit
codes:

```sh
scripts/count.sh start 40                           # 40 cold starts, net11.0
scripts/count.sh start 40 net10.0
BUSY=3 scripts/count.sh loop 10 net11.0 --seconds 120
```

## Measured

Ubuntu 24.04.5 on WSL2 (kernel 6.18, x64), .NET 11.0.0 and 10.0.11, each run a fresh process on two
CPUs (`taskset`), two client threads. "Fixed" and "control" are the runtime copies from
[fix-check](#checking-the-fix-fix-check).

`start`, cold start (exit 1 = `Start()` threw):

| Runtime | .NET 11.0.0 | .NET 10.0.11 |
|---|---|---|
| shipped | 80 of 80 threw | 80 of 80 threw |
| fixed | 0 of 80 | 0 of 80 |
| control | 79 of 80 threw | 78 of 80 threw |

After the exception, a new listener on the same port started right away failed with "Address already
in use" 79 of 79 times; after `GC.Collect()` and `GC.WaitForPendingFinalizers()` it got the port 79 of
79 times (78 started, 1 ran into the race again). `repro.cs`: shipped 10 of 10 threw, fixed 0 of 10.

`loop`, at most 120 s per run, with three busy loops on the two CPUs (exit 134 = the exception on a
thread-pool thread ended the process):

| Runtime | .NET 11.0.0 | .NET 10.0.11 |
|---|---|---|
| shipped | 7 of 10 runs ended, after 1-78 s; 503 exceptions out of `Start()` in 1.56 million starts | 4 of 5 ended, after 7-57 s; 150 out of `Start()` |
| fixed | 0 of 10 ended; 0 exceptions in 3.48 million starts | 0 of 5 ended; 0 exceptions in 1.50 million starts |
| control | 5 of 5 ended, after 2-39 s | |

So about one race in 70 hit the thread-pool form here. Without the busy loops that form is much rarer:
0 of 10 runs (shipped .NET 11) ended within 120 s, although `Start()` threw 222 times in 6.2 million
starts; in earlier runs without busy loops 3 of 10 ended.

## Checking the fix: `fix-check`

[fix-check/make-patched-runtime.sh](fix-check/make-patched-runtime.sh) copies an installed runtime
(the `dotnet` host, `host/` and `shared/Microsoft.NETCore.App/<version>`) into a folder of its own and
replaces `System.Net.HttpListener.dll` there with a copy in which `HttpEndPointListener`'s constructor
sets `_prefixes` and `_unregisteredConnections` before it creates the `SocketAsyncEventArgs` and calls
`Accept`, the proposed source change. [PatchHttpListener](fix-check/PatchHttpListener/Program.cs) does
that with Mono.Cecil and prints the constructor's IL before and after. The installed runtime is not
changed. With `--unchanged` it writes the copy the same way (plain IL, no ReadyToRun code, not signed)
without moving anything: a control for the rewrite itself. PatchHttpListener restores the
[Mono.Cecil](https://www.nuget.org/packages/Mono.Cecil) package from NuGet; the repro itself has no
dependencies.

```sh
fix-check/make-patched-runtime.sh 11.0.0 /tmp/dotnet-fixed
fix-check/make-patched-runtime.sh 11.0.0 /tmp/dotnet-control --unchanged
DOTNET=/tmp/dotnet-fixed/dotnet scripts/count.sh start 40
DOTNET=/tmp/dotnet-control/dotnet scripts/count.sh start 40
```
