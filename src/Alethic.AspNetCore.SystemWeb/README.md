# Alethic.AspNetCore.SystemWeb

Serves classic ASP.NET (System.Web) applications from an ASP.NET Core host, on Kestrel or HTTP.sys, in-process and
without IIS, on .NET 10 and .NET Framework 4.8.

Web Forms pages, handlers, session state, `web.config` and `bin` stay as they are: the library writes nothing into the
application's folder. Every request under the application's path runs through the classic ASP.NET pipeline, in the
same process as the server. On .NET Framework 4.8, ASP.NET runs in the host's own runtime; on .NET 10, the library
loads the .NET Framework runtime into the process, beside .NET 10, to run it.

## Usage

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

The .NET Framework host's project also needs `<PlatformTarget>x64</PlatformTarget>`, as the .NET SDK otherwise builds a
.NET Framework executable for x86, and the package `Microsoft.Extensions.Logging.Console`, version 8.0.1, for its log.
[Getting started](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/getting-started.md) has the
whole project file for each target.

Pass the application's folder as an absolute path: a relative one is resolved against the process's current directory.

A mapping takes every request under its path: map a nested path before its parent, and `/` last. See
[Mapping an application](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/mapping.md#several-applications-and-their-order).

## Requirements

- A host on .NET 10 or .NET Framework 4.8. The package has nothing for .NET 9 or earlier.
- Windows, with .NET Framework 4.8, on both targets.
- Full trust: an application set to partial trust fails to start, in either hosting mode.
- The application runs in the host's process, so with its bitness. Only 64-bit hosts are tested.
- On .NET 10, CET hardware shadow stacks off, because the .NET Framework runtime is not compatible with them. This
  package sets `<CetCompat>false</CetCompat>` in the host's project, unless the project sets it itself.
- Building and publishing put a `systemweb` folder beside the host; deploy it with the host.

## Limits

- This is ASP.NET's classic pipeline, as in IIS's classic mode. Modules and handlers register in `<system.web>`, and
  `<system.webServer>` is not read. APIs that need IIS's integrated pipeline (`Response.Headers`,
  `Server.TransferRequest`, WebSockets) throw `PlatformNotSupportedException`.
- Kestrel takes only ASCII in response header values: a header with anything else, a non-ASCII `Content-Disposition`
  file name or cookie value say, is dropped with a warning. On .NET 10, setting Kestrel's
  `ResponseHeaderEncodingSelector` to UTF-8 sends such values. Kestrel 2.3, on .NET Framework, has no such setting.
- A response can't send a file over 2 GB: System.Web sends one only under IIS, and here the request fails. This is
  untested.

[Coming from IIS](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/differences-from-iis.md) has
the rest.

## Documentation

The manual describes the latest version of the library.

- [The manual](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/README.md): what the library does,
  and the words it uses.
- [Getting started](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/getting-started.md)
- [Mapping an application](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/mapping.md)
- [One application at several paths](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/registered-applications.md)
- [External and integrated hosting](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/hosting-modes.md)
- [Recycling](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/recycling.md)
- [Starting, failing and stopping](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/starting-and-stopping.md)
- [Servers: Kestrel and HTTP.sys](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/servers.md)
- [Behind a reverse proxy](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/reverse-proxies.md)
- [What an application sees](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/the-request.md)
- [Windows sign-in and client certificates](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/sign-in-and-certificates.md)
- [Request bodies](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/request-bodies.md)
- [Responses](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/responses.md)
- [Threads and concurrency](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/threads.md)
- [Deployment](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/deployment.md)
- [Logging](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/logging.md)
- [Troubleshooting](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/troubleshooting.md)
- [Coming from IIS](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/differences-from-iis.md)
- [web.config settings](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/web-config.md)
- [API reference](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/blob/main/docs/api.md)

More at <https://github.com/alethic/Alethic.AspNetCore.SystemWeb>.
