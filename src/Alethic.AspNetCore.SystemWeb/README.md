# Alethic.AspNetCore.SystemWeb

Serve classic ASP.NET (System.Web) applications from Kestrel, in-process, without IIS or HTTP.sys, on .NET
Framework 4.8 and on .NET 10.

Web Forms pages, handlers, session state, `web.config` and `bin` stay as they are. Every request under the
application's path runs through the classic ASP.NET pipeline, in the same process as Kestrel. On .NET Framework 4.8
that is the application's own runtime; on .NET 10, it loads the .NET Framework runtime into the process beside
.NET 10.

## Usage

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

`MapSystemWeb` takes a virtual path (`/`, or for example `/legacy`) and the application's folder. It writes its
own small .NET Framework assembly, `Alethic.AspNetCore.SystemWeb.Shim.dll`, into the application's `bin` folder at startup.

## Requirements

- Windows, with .NET Framework 4.8.
- On .NET 10, CET hardware shadow stacks off, because the .NET Framework runtime is not compatible with them. This
  package sets `<CetCompat>false</CetCompat>` in the application that references it, unless the application sets it
  itself.

## Limits

This is ASP.NET's classic pipeline: `<system.webServer>` is not read, and APIs that need IIS's integrated pipeline
(`Response.Headers`, `Server.TransferRequest`, WebSockets) throw `PlatformNotSupportedException`.

More at <https://github.com/alethic/Alethic.AspNetCore.SystemWeb>.
