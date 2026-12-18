# Alethic.AspNetCore.SystemWeb

Serves classic ASP.NET (System.Web) applications from an ASP.NET Core host, on Kestrel or HTTP.sys, in-process and
without IIS, on .NET 10 and .NET Framework 4.8.

[![Build](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/actions/workflows/Alethic.AspNetCore.SystemWeb.yml/badge.svg)](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/actions/workflows/Alethic.AspNetCore.SystemWeb.yml)
[![NuGet](https://img.shields.io/nuget/vpre/Alethic.AspNetCore.SystemWeb.svg)](https://www.nuget.org/packages/Alethic.AspNetCore.SystemWeb)

Web Forms pages, handlers, session state, `web.config` and `bin` stay as they are: the library writes nothing into the
application's folder. It maps the application onto an ASP.NET Core pipeline. Every request under its path runs through
ASP.NET's classic pipeline, as in IIS's classic mode, in the same process as the server:

- **On .NET 10**, the library loads the .NET Framework runtime into the host's process, and runs ASP.NET there: one
  process, two runtimes.
- **On .NET Framework 4.8**, the server and ASP.NET share the host's runtime. The application runs in an AppDomain of
  its own or, integrated, in the host's own AppDomain.

## Quick start

```shell
dotnet add package Alethic.AspNetCore.SystemWeb --prerelease
```

```csharp
// .NET 10
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSystemWeb();

var app = builder.Build();
app.MapSystemWeb("/", @"C:\sites\legacy");
app.Run();
```

```csharp
// .NET Framework 4.8
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

static class Program
{
    static void Main()
    {
        new WebHostBuilder()
            .UseKestrel()
            .ConfigureLogging(logging => logging.AddConsole())
            .ConfigureServices(services => services.AddSystemWeb())
            .Configure(app => app.MapSystemWeb("/", @"C:\sites\legacy"))
            .Build()
            .Run();
    }
}
```

The .NET Framework host's project also needs:

- `<PlatformTarget>x64</PlatformTarget>`, as the .NET SDK otherwise builds a .NET Framework executable for x86;
- the package `Microsoft.Extensions.Logging.Console`, for its log:
  `dotnet add package Microsoft.Extensions.Logging.Console --version 8.0.1`.

[Getting started](docs/getting-started.md) has the whole project file for each target, and an application to serve.

Pass the application's folder as an absolute path: a relative one is resolved against the process's current directory.

A mapping takes every request under its path: map a nested path before its parent, and `/` last. See
[mapping](docs/mapping.md#several-applications-and-their-order).

## Documentation

[The manual](docs/README.md) starts with what the library does and the words it uses. Its chapters:

- [Getting started](docs/getting-started.md): from nothing to a classic page served by your host, on either target.
- [Mapping an application](docs/mapping.md): paths, several applications and their order, and what a mapping answers
  by itself.
- [One application at several paths](docs/registered-applications.md): registering an application by name, and what
  it must do about the paths it is served at.
- [External and integrated hosting](docs/hosting-modes.md): an AppDomain of the application's own, or the host's (.NET
  Framework only).
- [Recycling](docs/recycling.md): what a change to the application's files does, and choosing between `OnChange`,
  `Overlapped` and `Never`.
- [Starting, failing and stopping](docs/starting-and-stopping.md): when the application starts, what happens if it
  can't, and how it stops with the host.
- [Servers: Kestrel and HTTP.sys](docs/servers.md): choosing the server and setting it up on each target.
- [Behind a reverse proxy](docs/reverse-proxies.md): a host behind ARR, nginx or a load balancer.
- [What an application sees](docs/the-request.md): the request, server variables and state, and where they differ
  from IIS.
- [Windows sign-in and client certificates](docs/sign-in-and-certificates.md): how Windows users sign in, and how a
  client certificate reaches the application.
- [Request bodies](docs/request-bodies.md): how a body reaches the application, its limits, and slow clients.
- [Responses](docs/responses.md): flushing, files, disconnects and limits.
- [Threads and concurrency](docs/threads.md): how many requests run at once, what waits, and how to tune it.
- [Deployment](docs/deployment.md): what to ship, what the machine needs, and how to update a running application.
- [Logging](docs/logging.md): what the library logs, and how to see it on each target.
- [Troubleshooting](docs/troubleshooting.md): what a symptom or a message means, and how to fix it.
- [Coming from IIS](docs/differences-from-iis.md): what is different from IIS, and what replaces each IIS feature.
- [web.config settings](docs/web-config.md): which settings the library reads, honours, changes or ignores.
- [API reference](docs/api.md): each public method and option, its default, and when it fails.

## Requirements

- **A host on .NET 10 or .NET Framework 4.8.** The package has nothing for .NET 9 or earlier.
- **Windows, with .NET Framework 4.8**, on both targets: System.Web exists nowhere else.
- **Full trust.** An application set to partial trust fails to start, in either hosting mode.
- **The host's bitness.** The application runs in the host's process, so with its bitness. Only 64-bit hosts are
  tested.
- **On .NET 10, CET shadow stacks off**, as the .NET Framework runtime isn't compatible with them. The package sets
  `<CetCompat>false</CetCompat>` in the host's project, unless the project sets it itself.
- **The `systemweb` folder.** Building and publishing put a `systemweb` folder beside the host; deploy it with the
  host.

[Deployment](docs/deployment.md#what-the-machine-needs) has the detail.

## How it works

See [docs/architecture.md](docs/architecture.md), for contributors.

## Building

```shell
dotnet restore Alethic.AspNetCore.SystemWeb.slnx
dotnet msbuild -p:Configuration=Release Alethic.AspNetCore.SystemWeb.dist.msbuildproj
```

Packages land in `dist/nuget`, test suites in `dist/tests`. Each suite is an executable:
`dist/tests/Alethic.AspNetCore.SystemWeb.Tests/net48/Alethic.AspNetCore.SystemWeb.Tests.exe` and `dist/tests/Alethic.AspNetCore.SystemWeb.Tests/net10.0/Alethic.AspNetCore.SystemWeb.Tests.exe`.
`src/Alethic.AspNetCore.SystemWeb.Sample` serves a small Web Forms site on both targets, and
`src/Alethic.AspNetCore.SystemWeb.Sample.SingleProject` is one that is its own host.

## License

MIT; see [LICENSE](LICENSE).
