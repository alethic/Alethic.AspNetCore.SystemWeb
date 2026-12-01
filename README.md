# Huygens

Serve classic ASP.NET (System.Web) applications from Kestrel, in-process, without IIS or HTTP.sys, on .NET
Framework 4.8 and on .NET 10.

[![Build](https://github.com/alethic/huygens/actions/workflows/Huygens.yml/badge.svg)](https://github.com/alethic/huygens/actions/workflows/Huygens.yml)
[![NuGet](https://img.shields.io/nuget/v/Huygens.svg)](https://www.nuget.org/packages/Huygens)

Web Forms pages, handlers, session state, `web.config` and `bin` stay exactly as they are. Huygens maps the
application onto an ASP.NET Core pipeline, and every request under its path runs through the classic ASP.NET pipeline,
in the same process as Kestrel:

- **On .NET Framework 4.8**, Kestrel 2.3 runs in the application's own runtime, and ASP.NET in an AppDomain beside it.
- **On .NET 10**, Huygens loads the .NET Framework runtime into the .NET 10 process, beside .NET 10, and runs
  ASP.NET there. One process, two runtimes.

Either way, requests cross into ASP.NET's AppDomain through native function pointers, not remoting: on .NET 10 a call
measured about 0.7 µs.

The name: [Cassini](https://en.wikipedia.org/wiki/Cassini%E2%80%93Huygens) was the ASP.NET development server built on
the same hosting API. Huygens was the probe Cassini carried down to Titan.

## Using it

The setup reads the same on both targets; the host around it is each target's own.

```csharp
// .NET 10
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSystemWeb();

var app = builder.Build();
app.MapSystemWeb("/", @"C:\sites\legacy");
app.Run();
```

```csharp
// .NET Framework 4.8
new WebHostBuilder()
    .UseKestrel()
    .ConfigureServices(services => services.AddSystemWeb())
    .Configure(app => app.MapSystemWeb("/", @"C:\sites\legacy"))
    .Build()
    .Run();
```

`MapSystemWeb` takes a virtual path (`/`, or `/legacy` to mount the application under a path) and the application's
folder, and optionally further options: default documents, hidden path segments, whether to start the AppDomain at
once, and how long to wait for it to unload when the host stops.

## Requirements

- **Windows**, with .NET Framework 4.8: System.Web exists nowhere else.
- **On .NET 10, CET shadow stacks off.** .NET 9 and later mark an application's executable compatible with CET
  hardware shadow stacks, and the .NET Framework runtime is not: Windows would end the process the first time .NET
  Framework caught an exception. The package sets `<CetCompat>false</CetCompat>` in the referencing application unless
  it sets it itself, and Huygens refuses to start, with that advice, if shadow stacks are on.
- The application runs in the host process's bitness.

## What the classic pipeline cannot do

Huygens runs ASP.NET's classic pipeline: there is no IIS. So nothing reads `<system.webServer>`, and the APIs that
need IIS's integrated pipeline throw `PlatformNotSupportedException`: `Response.Headers`, `Request.Headers.Set`,
`Server.TransferRequest`, `Response.ClientDisconnectedToken`, `HttpContext.CurrentNotification` and WebSockets among
them. Modules and handlers register in `<system.web>`. Huygens serves default documents and hides `bin`, `App_Data`
and the other special folders itself, as IIS would.

## How it works

See [docs/architecture.md](docs/architecture.md).

## Building

```shell
dotnet restore Huygens.slnx
dotnet msbuild -p:Configuration=Release Huygens.dist.msbuildproj
```

Packages land in `dist/nuget`, test suites in `dist/tests`. Each suite is an executable:
`dist/tests/Huygens.Tests/net48/Huygens.Tests.exe` and `dist/tests/Huygens.Tests/net10.0/Huygens.Tests.exe`.
`src/Huygens.Sample` serves a small Web Forms site on both targets.

## License

MIT; see [LICENSE](LICENSE).
