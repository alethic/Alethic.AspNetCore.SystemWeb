# Alethic.AspNetCore.SystemWeb

Serve classic ASP.NET (System.Web) applications from Kestrel, in-process, without IIS or HTTP.sys, on .NET
Framework 4.8 and on .NET 10.

Web Forms pages, handlers, session state, `web.config` and `bin` stay as they are: the library writes nothing into the
application's folder. Every request under the application's path runs through the classic ASP.NET pipeline, in the
same process as Kestrel. On .NET Framework 4.8 that is the application's own runtime; on .NET 10, it loads the .NET
Framework runtime into the process beside .NET 10.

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

`MapSystemWeb` takes a virtual path (`/`, or for example `/legacy`) and the application's folder. ASP.NET loads the
library's own small .NET Framework assembly, `Alethic.AspNetCore.SystemWeb.Shim.dll`, from the `systemweb` folder that building or
publishing the host puts beside it. As under IIS, the application keeps one ASP.NET app ID, made from its folder and
virtual path, through every recycle and restart, so ASP.NET reuses what it compiled.

Give the folder as an absolute path, such as `Path.Combine(AppContext.BaseDirectory, "site")`: a relative one is
resolved against the process's current directory, not the content root, and a Windows service's is
`C:\Windows\System32`.

Each mapping takes every request under its path, so map a nested path before its parent, and `/` last: `MapSystemWeb`
refuses a mapping under one made before it on the same pipeline, and any on a branch made after `/` was mapped, as
none would ever get a request. A branch (`MapWhen`, `UseWhen` or `Map`) is not checked against its parent's other
mappings, so make it before its parent maps a path the branch also serves. On .NET 10, a `WebApplication` runs its
endpoints after its middleware, so those under a mapped path, and with `/` mapped all of them, answer only if
`app.UseRouting()` and `app.UseEndpoints(_ => { })` come before `MapSystemWeb`.

`MapSystemWeb` makes a request's path canonical below its own, as HTTP.sys would, and serves the request at that path:
a backslash (`%5C`) and an escaped slash (`%2F`) separate segments, and an empty segment (`//`) goes. `RawUrl` is the
canonical URL too. Middleware that runs before `MapSystemWeb` sees the path as Kestrel decoded it, not in canonical
form, so a check on paths there must allow for that; rules in the application's `web.config` apply to the canonical
path.

ASP.NET makes every URL from the application's one root, which is the path `MapSystemWeb` maps. To have an application
at another path, or at several, register it under a name, with a root of its own, and map the name:

```csharp
builder.Services.AddSystemWebApplication("shop", "/shop", @"C:\sites\shop");
// ...
app.MapSystemWebApplication("/apps/shop", "shop");
app.MapSystemWebApplication("/tenants/blue", "shop");
```

It is one application all the same. It gets each request as from a proxy in front of it: at its own root, with the path
the browser has it at in `X-Forwarded-Prefix`, and the browser's host, scheme and address in `X-Forwarded-Host`,
`X-Forwarded-Proto` and `X-Forwarded-For`. ASP.NET does nothing with these, so the application itself has to make its
redirects follow them, and its links unless they are relative. The repository's README shows how, and what a host does
that is behind a proxy itself. The application is a keyed service of the host's, so a host that has replaced the service
provider needs one that supports keyed services.

`MapSystemWeb` hosts an external application: ASP.NET creates an AppDomain for it, apart from the host's, and recycles
it after a change to its `web.config`, `bin` or code, as under IIS: the AppDomain unloads, and the next request waits
while another starts. Two other ways are an option away:

```csharp
app.MapSystemWeb("/", @"C:\sites\legacy", options => options.Recycling = SystemWebRecycling.Overlapped);
```

- `Overlapped`: the old AppDomain serves until a new one has started and answered the application's `WarmUpUrls`, `/` by
  default, without an error. One that doesn't work never serves. Two copies of the application run at once meanwhile.
- `Never`: for an application whose files only change while the process is stopped. ASP.NET ignores changes to them once
  it has started.

On .NET Framework, an application can also be integrated into the host:

```csharp
app.MapIntegratedSystemWeb("/", Path.Combine(AppContext.BaseDirectory, "site"));
```

It then runs in the host's own AppDomain, for as long as the process does, as the only classic ASP.NET application there:
changes to its files are not watched, and should it unload itself, the host stops. The host's folder is its `bin`, so one
`net48` project can be both, with the code of the pages compiled into the executable and the site's folder holding only
pages, static files and `web.config`. The repository's README has the details.

An application's code runs on threads of the library's own, so pages that wait hold up neither the server nor the host's
other endpoints. Up to 100 requests hold one at once per processor, and further ones wait until one is free, as many as
the application's `appRequestQueueLimit` lets wait; the option `MaxConcurrentThreads` sets another limit.

The Windows account that has signed in to the host, and the client's certificate, reach an application as they do from
IIS: as `User`, `Request.LogonUserIdentity` and `Request.ClientCertificate`, and for `<authorization>`, impersonation
and the permissions of files. On .NET 10, `Microsoft.AspNetCore.Authentication.Negotiate` signs users in on Kestrel. On
.NET Framework it takes HTTP.sys, with `Microsoft.AspNetCore.Server.HttpSys` in place of Kestrel and its
`EnableResponseCaching` off; the repository's README shows both.

## Requirements

- Windows, with .NET Framework 4.8.
- On .NET 10, CET hardware shadow stacks off, because the .NET Framework runtime is not compatible with them. This
  package sets `<CetCompat>false</CetCompat>` in the application that references it, unless the application sets it
  itself.
- The `systemweb` folder beside the host. Earlier versions copied `Alethic.AspNetCore.SystemWeb.Shim.dll` and its `.pdb` into
  the application's `bin`; delete them, as nothing uses them any more.
- Full trust: an application set to partial trust fails to start.

## Limits

This is ASP.NET's classic pipeline: `<system.webServer>` is not read, and APIs that need IIS's integrated pipeline
(`Response.Headers`, `Server.TransferRequest`, WebSockets) throw `PlatformNotSupportedException`.

Kestrel takes only ASCII in response header values: a header with anything else, a non-ASCII `Content-Disposition`
file name or cookie value say, is dropped with a warning. On .NET 10, setting Kestrel's `ResponseHeaderEncodingSelector`
to UTF-8 sends such values as IIS does.

Beside ASP.NET's `maxRequestLength`, Kestrel's `MaxRequestBodySize` applies to a request's body, 30 MB by default. And
ASP.NET sends nothing beyond a file's first 2 GB.

More at <https://github.com/alethic/Alethic.AspNetCore.SystemWeb>.
