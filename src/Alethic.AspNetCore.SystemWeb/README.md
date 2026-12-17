# Alethic.AspNetCore.SystemWeb

Serve classic ASP.NET (System.Web) applications from Kestrel, in-process, without IIS or HTTP.sys, on .NET
Framework 4.8 and on .NET 10.

Web Forms pages, handlers, session state, `web.config` and `bin` need no changes; the library adds only a small
assembly of its own to `bin`. Every request under the application's path runs through the classic ASP.NET pipeline,
in the same process as Kestrel. On .NET Framework 4.8 that is the application's own runtime; on .NET 10, it loads the
.NET Framework runtime into the process beside .NET 10.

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
own small .NET Framework assembly, `Alethic.AspNetCore.SystemWeb.Shim.dll`, and its `.pdb` into the application's `bin`
folder at startup, and again before each new AppDomain, should a deployment have removed or replaced them.

Give the folder as an absolute path, such as `Path.Combine(AppContext.BaseDirectory, "site")`: a relative one is
resolved against the process's current directory, not the content root, and a Windows service's is
`C:\Windows\System32`.

Each mapping takes every request under its path, so map a nested path before its parent, and `/` last: `MapSystemWeb`
refuses a mapping under one made before it on the same pipeline, and any on a branch made after `/` was mapped, as
none would ever get a request. A branch (`MapWhen`, `UseWhen` or `Map`) is not checked against its parent's other
mappings, so make it before its parent maps a path the branch also serves. On .NET 10, a `WebApplication` runs its
endpoints after its middleware, so those under a mapped path, and with `/` mapped all of them, answer only if
`app.UseRouting()` and `app.UseEndpoints(_ => { })` come before `MapSystemWeb`.

A request whose path is not canonical, with a backslash (`%5C`) or an empty segment (`//`) say, is redirected to the
canonical path, so that `Map`, `UseWhen` and any middleware before `MapSystemWeb` route the request that is served on
the path ASP.NET gets.

## Requirements

- Windows, with .NET Framework 4.8.
- On .NET 10, CET hardware shadow stacks off, because the .NET Framework runtime is not compatible with them. This
  package sets `<CetCompat>false</CetCompat>` in the application that references it, unless the application sets it
  itself.
- Write access to the application's `bin` folder for the host's account, or to the application's folder if it has no
  `bin`, at the first start and after each upgrade. Where `bin` must stay read-only, put
  `Alethic.AspNetCore.SystemWeb.Shim.dll` and its `.pdb` in it beforehand, the same as those in the `systemweb` folder
  beside the host: identical files are left alone.

## Limits

This is ASP.NET's classic pipeline: `<system.webServer>` is not read, and APIs that need IIS's integrated pipeline
(`Response.Headers`, `Server.TransferRequest`, WebSockets) throw `PlatformNotSupportedException`.

Kestrel takes only ASCII in response header values: a header with anything else, a non-ASCII `Content-Disposition`
file name or cookie value say, is dropped with a warning. On .NET 10, setting Kestrel's `ResponseHeaderEncodingSelector`
to UTF-8 sends such values as IIS does.

More at <https://github.com/alethic/Alethic.AspNetCore.SystemWeb>.
