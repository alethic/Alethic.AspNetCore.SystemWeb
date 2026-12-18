# Alethic.AspNetCore.SystemWeb

Serve classic ASP.NET (System.Web) applications from Kestrel, in-process, without IIS or HTTP.sys, on .NET
Framework 4.8 and on .NET 10.

[![Build](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/actions/workflows/Alethic.AspNetCore.SystemWeb.yml/badge.svg)](https://github.com/alethic/Alethic.AspNetCore.SystemWeb/actions/workflows/Alethic.AspNetCore.SystemWeb.yml)
[![NuGet](https://img.shields.io/nuget/v/Alethic.AspNetCore.SystemWeb.svg)](https://www.nuget.org/packages/Alethic.AspNetCore.SystemWeb)

Web Forms pages, handlers, session state, `web.config` and `bin` stay exactly as they are: the library writes nothing
into the application's folder. It maps the application onto an ASP.NET Core pipeline, and every request under its path
runs through the classic ASP.NET pipeline, in the same process as Kestrel:

- **On .NET Framework 4.8**, Kestrel 2.3 runs in the application's own runtime, and ASP.NET in an AppDomain beside it.
- **On .NET 10**, it loads the .NET Framework runtime into the .NET 10 process, beside .NET 10, and runs
  ASP.NET there. One process, two runtimes.

Either way, requests cross into ASP.NET's AppDomain through native function pointers, not remoting: on .NET 10 a call
measured about 0.7 µs.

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
once, whether a change to the application's files [recycles](#recycling) it, what a new AppDomain is asked for before it
takes over, how many [threads](#threads) the requests may hold at once, how much of a
[request's body](#large-requests-and-responses) to read before the application gets it, and how long to wait for an
AppDomain to unload when the host stops.

Give the folder as an absolute path, such as `Path.Combine(AppContext.BaseDirectory, "site")`: a relative one is
resolved against the process's current directory, not the content root, and a Windows service's is
`C:\Windows\System32`.

As under IIS, an application keeps one ASP.NET app ID, made from its folder and virtual path, through every recycle
and every restart of the host, so ASP.NET reuses what it compiled into Temporary ASP.NET Files.

Each mapping takes every request under its path, as ASP.NET answers them all, 404s included, so nothing added to the
pipeline after it sees one. Map a nested path before its parent, and `/` last: `MapSystemWeb` refuses a mapping under
one made before it on the same pipeline, and any on a branch made after `/` was mapped, as none would ever get a
request. A branch (`MapWhen`, `UseWhen` or `Map`) is not checked against its parent's other mappings, so make it
before its parent maps a path the branch also serves. On .NET 10, a `WebApplication` runs its endpoints (`MapGet`,
controllers, Razor Pages) after its middleware, so those under a mapped path, and with `/` mapped all of them, answer
only if `app.UseRouting()` and `app.UseEndpoints(_ => { })` come before `MapSystemWeb`.

Kestrel decodes a request's path but does not make it canonical, as HTTP.sys would: `%5C` becomes a backslash, `%2F`
stays as it is, and so does an empty segment, as in `/legacy//Default.aspx`. `MapSystemWeb` takes a request under its
path as Kestrel decoded it, then makes the rest of the path canonical and serves the request at that path, as IIS serves
the URL HTTP.sys made canonical; `RawUrl` is the canonical URL too. Middleware that runs before `MapSystemWeb` sees the
path as Kestrel decoded it, not in canonical form, so a check on paths there must allow for that; rules in the
application's `web.config` apply to the canonical path.

## One application at several paths

ASP.NET knows an application by one root, which it is given when the AppDomain starts, and makes the application's URLs
from that: those for `~/`, those of `VirtualPathUtility`, the redirect to a login page. `MapSystemWeb` gives it the path
it maps, so where browsers have the application at that path, its URLs are right.

To have an application at any other path, or at several, register it under a name, with a root of its own, and map the
name:

```csharp
// .NET 10
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSystemWebApplication("shop", "/shop", @"C:\sites\shop");

var app = builder.Build();
app.MapSystemWebApplication("/apps/shop", "shop");
app.MapSystemWebApplication("/tenants/blue", "shop");
app.Run();
```

It is one application all the same, with one AppDomain, session state and cache, which the first of its mappings starts.
As with `MapSystemWeb`, map a nested path before its parent, and `/` last. On .NET Framework,
`AddIntegratedSystemWebApplication` registers an [integrated](#external-and-integrated) application.

The application is a keyed service of the host's, under its name. The service provider of ASP.NET Core supports keyed
services on both targets; a host that has replaced it needs one that does too.

The application gets each request as from a proxy in front of it: at its own root, `Request.RawUrl` included, with what
the browser asked for in headers.

| Header | What it says |
| --- | --- |
| `X-Forwarded-Prefix` | the path the browser has the application at, as `Request.ApplicationPath` would say it, but escaped: `/apps/shop`, or `/` |
| `X-Forwarded-Host` | the host the browser asked for, with its port if it has one |
| `X-Forwarded-Proto` | `http` or `https` |
| `X-Forwarded-For` | the client's address |

The application can rely on these: the host makes them itself, for every request, and passes on none that a client sent.

**ASP.NET does nothing with them, so the rest is the application's job**, as behind any proxy. A relative URL in a page
needs nothing, and most of Web Forms' controls write theirs relative to the page, a form's action included. But all of
these name the application's own root, which is not where the browser has it:

- redirects, the one to a login page and even a relative one among them, as ASP.NET fills in the whole path
- `ResolveUrl`, `VirtualPathUtility`, and a `Menu`, `TreeView` or `SiteMapPath` with its URLs from a site map
- MVC's `Url.Action`, `Html.ActionLink`, `Html.BeginForm` and `~/`
- the path of a cookie the application sets for its root, which then doesn't come back, as ASP.NET's own, for `/`, do

For a link, `VirtualPathUtility` takes another root:

```csharp
VirtualPathUtility.ToAbsolute("~/products.aspx", Request.Headers["X-Forwarded-Prefix"]) // /apps/shop/products.aspx
```

All its paths share ASP.NET's output cache, so a cached page with such a link needs `VaryByHeader="X-Forwarded-Prefix"`
in its `OutputCache` directive. Otherwise browsers at one path get the links of another.

For redirects, the application's `Global.asax` can see to them in one place, while its code goes on redirecting to `~/`:

```csharp
protected void Application_PreSendRequestHeaders(object sender, EventArgs e)
{
    string prefix = Request.Headers["X-Forwarded-Prefix"];
    if (prefix == null || Response.RedirectLocation == null)
        return;

    Uri location, root = new Uri(Request.Url, VirtualPathUtility.AppendTrailingSlash(Request.ApplicationPath));
    if (Uri.TryCreate(Request.Url, Response.RedirectLocation, out location) && root.IsBaseOf(location))
        Response.RedirectLocation = VirtualPathUtility.AppendTrailingSlash(prefix) + root.MakeRelativeUri(location).OriginalString;
}
```

That takes in the redirects ASP.NET sends to a login page and to an error page of `customErrors`. It can't change one in
an `UpdatePanel`'s partial postback, whose URL is in the response's body by then.

An application has no say in the URLs of ASP.NET's own scripts, `WebResource.axd` and `ScriptResource.axd`, which name
its own root. If its pages use them, as those with validators or a `ScriptManager` do, map it at its own root as well,
for browsers to get them there.

**If browsers have the application at one path after all, it needs none of this.** Make that path its root, even if it
isn't the one the host sees because a proxy in front takes a part of it off: for browsers at `/portal/shop`, register it
with the root `/portal/shop` and map it at `/shop`. The host still has to take that part over, as below, for the
redirects it sends itself, from a folder's URL to the one with a slash.

**A host that is behind a proxy itself** first has to take over what that proxy's headers say, as the application's are
made from the request as it is when it gets to the mapping:

```csharp
// .NET 10
app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.All });
app.MapSystemWebApplication("/apps/shop", "shop");
```

That moves the proxy's `X-Forwarded-Prefix` into `Request.PathBase`, for a proxy ASP.NET Core is told to trust: by
itself it trusts only one on the same computer. The `UseForwardedHeaders` there is for .NET Framework knows the other
headers only, so such a host has to set `PathBase` itself.

An application mapped with `MapSystemWeb` gets its requests in the same way where its path is only a part of the one the
browser has: under an outer `Map`, after `UsePathBase`, or behind such a proxy. Otherwise it gets the headers the client
sent, as under IIS, and shouldn't rely on these.

## External and integrated

There are two ways to host an application, each with a method of its own:

| | External: `MapSystemWeb` | Integrated: `MapIntegratedSystemWeb` |
| --- | --- | --- |
| Host | .NET 10 or .NET Framework | .NET Framework only |
| AppDomain | one ASP.NET creates for the application, apart from the host's | the host's own, so the process has one |
| A change to `web.config` or `bin` | recycles it: ASP.NET unloads the AppDomain, and the next request starts another; or another takes over first, or nothing happens, [as you choose](#recycling) | takes a new process: nothing is watched, and nothing recycles |
| Assemblies | the application's own `bin` | the host's folder |
| Applications in a process | any number | one, and no external ones beside it |

```csharp
app.MapIntegratedSystemWeb("/", Path.Combine(AppContext.BaseDirectory, "site"));
```

An integrated application lives as long as the process. Its assemblies aren't shadow-copied, so they stay locked while it
runs. When the host stops, the application ends as it would in an AppDomain that unloads: its requests finish,
registered objects stop, `Application_End` runs, and so do its handlers of `AppDomain.DomainUnload`. But its threads
aren't aborted.

If it ends itself, the host stops, as nothing could start it again in that process: by calling
`HttpRuntime.UnloadAppDomain()`, by an `idleTimeout` in its `web.config`, or because ASP.NET finds at its first request
that it can't initialize it. That is an ordinary stop, with a critical entry in the log, and the exit code is the
host's: what runs the process must start it again after that too.

Partial trust and a custom default cache provider (`<cache defaultProvider="…">`) are refused, as only an AppDomain made
for the application can have them. "Integrated" is about the host, not IIS's integrated pipeline: the application runs in
the classic pipeline either way.

### One project

An integrated application can be its own host, in one SDK-style `net48` project. The code of its pages
is compiled into the executable with `Program.cs`, its libraries are the project's references, and `site` has only
content: pages, controls, static files and `web.config`.

```xml
<PropertyGroup>
    <TargetFramework>net48</TargetFramework>
    <OutputType>Exe</OutputType>
</PropertyGroup>

<ItemGroup>
    <Reference Include="System.Web" />
    <Content Include="site\**\*" Exclude="site\**\*.cs" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

`src/Alethic.AspNetCore.SystemWeb.Sample.SingleProject` is one. ASP.NET compiles the pages against the executable and every
assembly beside it, finds types that `web.config` and `Inherits` name without an assembly there, runs their
`PreApplicationStartMethod`s, and compiles the pages again when one of them changes. What differs from an application with
a `bin`:

- **The host's folder has the only assemblies.** A `bin` in the site isn't looked in, though ASP.NET still reads the names
  in it: an assembly the host has too is the host's, and one it hasn't fails the application.
- **Binding redirects are the host's**, in its `.exe.config`, where the build writes them. Those in `web.config` do nothing.
- **`AppDomain.BaseDirectory` is the host's folder.** `HttpRuntime.BinDirectory` still says the site's `bin`.
- **`ConfigurationManager` reads the application's `web.config`** once it is mapped, for the host too. What the host made
  .NET Framework read before that, `system.net` settings say, stays as the host's file has it.
- **The site needs a folder of its own.** `MapIntegratedSystemWeb` refuses one that has the host's folder in it, as
  ASP.NET would serve the host's assemblies and settings, unless that is below a hidden segment, such as `bin`.
- Map the application before the host uses anything in System.Web itself.

On .NET 10 the two stay apart: the application's code runs on .NET Framework, so it can't be compiled into the host.

## Large requests and responses

As under IIS, an application gets a request once the first 48 KB of its body have come, or all of a shorter one, and the
rest as the client sends it. `Request.InputStream`, `Form` and `Files` wait for all of it; a stream from
`GetBufferlessInputStream` hands it on as it comes. The `UploadReadAheadSize` option says how much comes first:

```csharp
app.MapSystemWeb("/", @"C:\sites\legacy", options => options.UploadReadAheadSize = 0);
```

With `0` an application can answer before any of the body has come, to refuse it say. With more than the longest body it
gets every request whole: a client that sends slowly then holds no [thread](#threads), but its body is all in memory.

Of a request's body:

- **Two limits apply to it**: ASP.NET's `maxRequestLength`, 4 MB by default, which only `GetBufferlessInputStream(true)`
  does without, and Kestrel's `MaxRequestBodySize`, 30 MB by default, over which the client gets a 413.
  `requestFiltering`'s `maxAllowedContentLength` is not read.
- **One that breaks off is an error** to whoever reads it, where `Request.InputStream` under IIS just ends early.
- **What the application leaves of it** is read all the same, and dropped, so a client that looks for the answer only
  once it has sent everything gets it: for up to 2 minutes after the response, as under IIS, and then the connection
  closes. But an application that answers at length while it still reads such a client's body gets stuck with it, as
  under IIS, once what lies between the two is full: here after some 5 MB.
- **Middleware that changes it** before the application gets it has to change its `Content-Length` too, or remove it, as
  ASP.NET reads no further than that. ASP.NET Core's own request decompression doesn't, and is allowed for.
- **Over HTTP/2**, which .NET 10 speaks, the bodies of all of a connection's requests share a limit on how much may come
  before anybody has read it, 1 MB by default. ASP.NET runs the requests of a session one at a time, and the bodies of
  those that wait would keep the one that runs from getting the rest of its own. So the library raises that limit to
  what a connection's requests may send in all, 75 MB by default, unless the host sets Kestrel's
  `Http2.InitialConnectionWindowSize` itself.

Of a response:

- **A flush waits for a client that reads slowly**, once over 256 KB are on their way to it, and throws an
  `HttpException` once the client has gone, as under IIS. A request that flushes nothing has all of its response in
  memory until it ends, and then holds no thread for the client.
- **`FlushAsync` holds no thread while it waits**, in an asynchronous handler, or in a task that a page has registered
  with `RegisterAsyncTask`. Await it before you write on: what is written meanwhile is lost, as under IIS's classic
  pipeline.
- **Files** sent with `TransmitFile` or `WriteFile`, and static ones, are read as they go out. Until then one over 64 KB
  can't be written to, but it can be deleted, or replaced by another. Once the flush that sends a file has returned, it
  may be changed too. What the application doesn't flush goes out after the request has ended. ASP.NET sends nothing
  beyond a file's first 2 GB here, as it takes lengths and offsets over that from IIS only: the request fails.
- **One that can't go out whole**, as a file in it is gone, say, is answered with a 500, or ends with the connection if
  it has begun, and never looks whole. One whose `Content-Length` the application sets ends there: what comes after
  that is dropped, with a warning in the log.
- **Middleware that cancels `HttpContext.RequestAborted`**, as ASP.NET Core's request timeouts do, ends the request as a
  client that goes does. The next flush throws, `Response.IsClientConnected` says `false`, and the response breaks off.
  If it hadn't begun, request timeouts answer with 504, once the application has ended the request.

**A client that stalls** is Kestrel's to give up on: see its `MinRequestBodyDataRate` and `MinResponseDataRate`, each
240 bytes a second by default. But that is an average over the whole body. A client that has sent 1 MB at once, and then
stops, has over an hour before it falls below that. `executionTimeout` ends a request whose thread waits for it sooner,
after 110 seconds by default, but not with `debug="true"`.

## Windows users and client certificates

An application learns from the host, as it would from IIS, which Windows account has signed in, and what certificate the
client has. Signing users in and asking for certificates is up to the host.

### Windows users

On .NET 10, the package `Microsoft.AspNetCore.Authentication.Negotiate` signs them in on Kestrel:

```csharp
builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
builder.Services.AddAuthorization(options => options.FallbackPolicy = options.DefaultPolicy);
builder.Services.AddSystemWeb();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapSystemWeb("/", @"C:\sites\legacy");
```

Everyone has to sign in then. Where the application says who has to, with `<deny users="?" />` for instance, leave out
the authorization, and ask whomever the application turns away:

```csharp
app.UseAuthentication();
app.Use((context, next) =>
{
    context.Response.OnStarting(() => context.Response.StatusCode == 401 ? context.ChallengeAsync() : Task.CompletedTask);
    return next();
});
app.MapSystemWeb("/", @"C:\sites\legacy");
```

On .NET Framework, Kestrel can't sign in Windows users. HTTP.sys can, with the package
`Microsoft.AspNetCore.Server.HttpSys`, which .NET 10 has in it. Applications run on it as they do on Kestrel, and it
goes in place of `UseKestrel`:

```csharp
new WebHostBuilder()
    .UseHttpSys(options =>
    {
        options.UrlPrefixes.Add("http://+:80/"); // as an administrator, or after netsh http add urlacl
        options.Authentication.Schemes = AuthenticationSchemes.Negotiate | AuthenticationSchemes.NTLM;
        options.Authentication.AllowAnonymous = true; // the application says who has to sign in; false: everyone
        options.EnableResponseCaching = false; // or a static file that changes is served as it was, for up to a day
    })
```

- **The account is the application's user**: `User`, if its `<authentication>` has the mode `Windows`, which is the
  default, and `Request.LogonUserIdentity` and `LOGON_USER` with any. In that mode ASP.NET also gives a file only to an
  account that may read it. With `<identity impersonate="true" />` the application's code runs as that account.
- **Users the host has signed in any other way**, with a cookie for instance, have not signed in as far as ASP.NET is
  concerned. Its own forms authentication works as ever.
- **Where nobody has signed in**, ASP.NET goes by the account the host runs under, as it does under IIS by the one set
  for anonymous users. That one may most likely read the whole site: if the permissions of files are to keep some from
  them, have everyone sign in. If it may not write to a file, an `.ashx` for instance, a `PUT` or `DELETE` to that gets
  a 401. `<remove name="FileAuthorization" />` in `<httpModules>` has ASP.NET look at no permissions at all.
- **To impersonate others**, the host's account needs the right to *impersonate a client after authentication*, which
  services and administrators have.

### Client certificates

Kestrel asks for one if told to:

```csharp
builder.WebHost.ConfigureKestrel(options => options.ConfigureHttpsDefaults(https =>
    https.ClientCertificateMode = ClientCertificateMode.AllowCertificate));
```

The application finds it in `Request.ClientCertificate` and the `CERT_*` server variables, as from IIS. Whatever the
server has let in is valid to the application. Kestrel lets in what Windows trusts, or what your
`ClientCertificateValidation` says. `web.config`'s `<access sslFlags="…" />` is not read.

On HTTP.sys, the binding or `ClientCertificateMethod` says whether clients are asked. On .NET Framework its server asks
only once something looks for the certificate, and the library leaves that to you:

```csharp
app.Use(async (context, next) =>
{
    var certificate = await context.Connection.GetClientCertificateAsync();
    context.Features.Set<ITlsConnectionFeature>(new TlsConnectionFeature { ClientCertificate = certificate });
    await next();
});
```

## Recycling

An external application recycles as under IIS, unless you choose otherwise. ASP.NET watches its files, and after a
change to what it runs on, `web.config`, `Global.asax`, `bin` or `App_Code` say, it unloads the AppDomain once its
requests have finished; the next request waits while another starts. The application's `Recycling` option has the
choice:

| `SystemWebRecycling` | After such a change |
| --- | --- |
| `OnChange`, the default | the AppDomain unloads, and the next request starts another |
| `Overlapped` | the AppDomain serves until another has started, warmed up and taken over |
| `Never` | nothing happens until the process restarts |

### Overlapped

```csharp
app.MapSystemWeb("/", @"C:\sites\legacy", options =>
{
    options.Recycling = SystemWebRecycling.Overlapped;
    options.WarmUpUrls.Add("/products/Default.aspx");
});
```

No request waits for the application to start again. When ASP.NET is to unload the AppDomain, after a change or because
the application called `HttpRuntime.UnloadAppDomain()`, that one goes on serving. Another starts beside it, on the files
as they are by then, and gets a request for each of the `WarmUpUrls`: `/`, and those you add. Once it has answered them
without an error, it takes over, and the old one unloads as its last requests finish.

- **A version that doesn't work never serves.** If the new AppDomain doesn't start, or one of those requests ends in an
  error, the old one goes on serving. The log has the error, and another attempt follows, after 5 seconds at first and
  later every minute, so a broken deployment only has to be put right.
- **An error is a status of 500 or above**, and what would be one but for `customErrors` or `Application_Error`. So is a
  control, master page or assembly that the page needs and that isn't there, though ASP.NET has a 404 for it. A 404 for
  the page itself will do as an answer, and so will one the application throws. So will an error that a page answers
  itself, in a `catch`, `Page_Error` or its `ErrorPage`: then have a page to warm up with that says 500 when the
  application doesn't work.
- **Two copies run side by side for a while**, and the new one's `Application_Start` comes before the old one's
  `Application_End`. Leave an application that needs something for itself alone, a locked file say, at `OnChange`: the
  new copy would fail, or wait, for as long as the old one has it. And an `Application_End` that changes what ASP.NET
  watches, `bin` say, has the new copy recycle in its turn, over and over: less and less often, up to once a minute, and
  the log says so.
- **The old copy stays as it was**, its pages with the code they were compiled for, and what it keeps in ASP.NET's cache
  until a file changes, data files included. Only what it first needs by then it reads as the deployment left it, a page
  nobody had asked for say, and so it does a folder's own `web.config` once nobody has asked for anything in that folder
  for a minute; and static files are the new ones at once. This begins with the first change that recycles, so have a
  deployment copy `bin` before the pages; and it lasts until a new copy has taken over, so don't leave a broken
  deployment at that.
- **What it has in memory goes with it**, in-process session state and ASP.NET's cache included, as on any recycle.
- **The old copy goes first in three cases**, and requests wait for the new one, or get its error: for an
  `App_Offline.htm`, which takes the application offline at once; if ASP.NET takes more than 5 minutes to create the new
  AppDomain; and, as with `OnChange`, if `compilation`'s `optimizeCompilations` is on in `web.config`, with which the
  new copy would get the old one's `App_Code`. The log says so.
- **An AppDomain with nothing to serve just unloads**, as with `OnChange`, and the next request starts another: after an
  `idleTimeout` in `web.config`, if ASP.NET can't initialize the application, or if its `Application_Start` calls
  `HttpRuntime.UnloadAppDomain()` because it can't do without what failed.

The requests come from the host itself, not through the server, for `localhost`, with the User-Agent
`Mozilla/5.0 (compatible; Alethic.AspNetCore.SystemWeb-WarmUp)`. No client gets their answers: ASP.NET's output cache
doesn't keep them. An application that goes by its host name, or wants HTTPS, needs whole URLs, and not the default:

```csharp
options.WarmUpUrls.Clear();
options.WarmUpUrls.Add("https://www.example.com/products/");
```

### Never

```csharp
app.MapSystemWeb("/", @"C:\sites\legacy", options => options.Recycling = SystemWebRecycling.Never);
```

This is for an application whose files only ever change while the process is stopped, as when a deployment replaces the
whole service. ASP.NET watches none of its files once it has started, whatever `fcnMode` its `web.config` sets. An
integrated application never has them watched. Either way:

- **What ASP.NET has read or compiled stays as it was** until the process restarts: the application's `web.config`,
  `bin`, pages. So does what the application keeps until a file changes, in ASP.NET's cache or in a `MemoryCache` with a
  `HostFileChangeMonitor`; a `FileSystemWatcher` of its own still works. What it first needs later, the pages of a
  folder nobody has asked for yet say, it reads as it is by then, and so it does a folder's own `web.config` once nobody
  has asked for anything in that folder for a minute. So a deployment over a running application leaves it half old and
  half new: stop the process, replace the files, and start it again.
- **Static files are served as they are.** A change to who may read one counts once nobody has asked for it for a
  minute.
- **An `App_Offline.htm` doesn't take it offline**, unless it is there at the application's first request. ASP.NET then
  answers with it, and ends the application 10 seconds later.
- **The application can still end**: because ASP.NET can't initialize it, on its `web.config` or `App_Code` say, by
  calling `HttpRuntime.UnloadAppDomain()`, or by an `idleTimeout` in its `web.config`. An external one starts again at
  its next request, on the files as they are by then; an integrated one stops the host.
- **An `Application_Start` that throws doesn't end it.** ASP.NET's classic pipeline runs it once, answers that request
  with the error, and the next ones from the application as far as it got; with files watched, until a change recycles
  it. One that can't do without what failed can call `HttpRuntime.UnloadAppDomain()` there.

## Threads

An application's code runs on threads of the library's own, not on the server's. A page holds one while its code runs or
waits, for a database say, or for its client to send more or to take more. An asynchronous page, handler or action gives
it back at its first `await`. So pages that wait hold up neither the server nor the host's own endpoints, though pages
that compute share the processors with them.

Up to 100 requests hold one at once per processor the process may run on, though no more than 500 in a 32-bit process.
Further ones wait until one is free, and the log says so: as many as the application's `appRequestQueueLimit` lets wait,
5,000 unless its `web.config` says otherwise, and the rest get 503, as from ASP.NET's own queue. One whose client gives
up stops waiting. IIS's default, integrated pipeline has no such limit, but there the threads come one or two a second,
where these all come at once. An application that has more requests wait at a time, as with synchronous long polling,
needs a higher one:

```csharp
app.MapSystemWeb("/", @"C:\sites\legacy", options => options.MaxConcurrentThreads = 5000);
```

Each AppDomain has as many. So if an application's pages all hang, a recycle helps: the requests that wait go on to the
next AppDomain.

Each thread has half a megabyte of stack, as under IIS. On .NET 10 the .NET Framework runtime commits all of it, so that
is what each page that waits takes there.

What follows an `await` runs on .NET Framework's thread pool, and so do the tasks that pages start. On .NET Framework
the server has its threads from there too. The pool starts as many threads as there are processors without delay, then
one or two a second at best; for one that waits for a request's client it starts another at once, up to 100 per
processor. An application that has many of them wait for something else can have it start more at once, in its
`Application_Start` say:

```csharp
ThreadPool.SetMinThreads(100, 100);
```

On .NET 10 that has to be in the application's code. In the host's, `ThreadPool` is .NET 10's. It holds for the whole
process, whichever applications start after it, though not while ASP.NET creates their AppDomains.

## Requirements

- **Windows**, with .NET Framework 4.8: System.Web exists nowhere else.
- **On .NET 10, CET shadow stacks off.** .NET 9 and later mark an application's executable compatible with CET
  hardware shadow stacks, and the .NET Framework runtime is not: Windows would end the process the first time .NET
  Framework caught an exception. The package sets `<CetCompat>false</CetCompat>` in the referencing application unless
  it sets it itself, and the library refuses to start, with that advice, if shadow stacks are on.
- **The `systemweb` folder beside the host**, which building or publishing the host puts there. ASP.NET loads the
  library's own .NET Framework assembly, `Alethic.AspNetCore.SystemWeb.Shim.dll`, from it. Earlier versions of the library copied
  that assembly and its `.pdb` into the application's `bin`. Delete them: nothing uses them any more, and an integrated
  application whose host is in that `bin` can't compile its pages beside them.
- **Full trust.** An application set to partial trust (`<trust level="Medium" />`, say) fails to start: ASP.NET then
  lets no assembly from outside the application's folder load.
- The application runs in the host process's bitness.

## What the classic pipeline cannot do

This is ASP.NET's classic pipeline: there is no IIS. So nothing reads `<system.webServer>`, and the APIs that
need IIS's integrated pipeline throw `PlatformNotSupportedException`: `Response.Headers`, `Request.Headers.Set`,
`Server.TransferRequest`, `Response.ClientDisconnectedToken`, `HttpContext.CurrentNotification` and WebSockets among
them. Modules and handlers register in `<system.web>`. The library serves default documents and hides `bin`, `App_Data`
and the other special folders itself, as IIS would.

Kestrel takes only ASCII in response header values, where IIS sends ASP.NET's UTF-8: a header with anything else, a
non-ASCII `Content-Disposition` file name or cookie value say, is dropped with a warning. On .NET 10, setting
Kestrel's `ResponseHeaderEncodingSelector` to UTF-8 sends such values as IIS does.

## How it works

See [docs/architecture.md](docs/architecture.md).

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
