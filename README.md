# dotnet-bug-repros

Minimal repros for bugs in .NET, one per branch. Each branch stands on its own: the code and a README
with the commands, the expected and actual output, and a link to the upstream report.

| Branch | Bug | Upstream |
|---|---|---|
| [`httplistener-start-race`](https://github.com/Bineroflux/dotnet-bug-repros/tree/httplistener-start-race) | Managed `HttpListener` (Linux/macOS): `Start()` throws `ArgumentNullException`, or the process crashes, when a client connects while it starts | [dotnet/runtime#138693](https://github.com/dotnet/runtime/issues/138693); earlier report [dotnet/runtime#28658](https://github.com/dotnet/runtime/issues/28658) (closed 2019 without a fix, locked) |

To get one:

```sh
git clone -b <branch> https://github.com/Bineroflux/dotnet-bug-repros
```

Everything here is under the [MIT No Attribution license](LICENSE): use it for anything.
