# Troubleshooting

Find the symptom below, or search this page for the message you see. Each entry gives the message, what causes it and
what to do, with a link to the chapter that has the detail. Messages are quoted as the library writes them, with the
placeholders a log fills in. [Logging](logging.md#the-messages-by-when-they-appear) lists every one by when it appears.

## The host doesn't start

Where the exception comes out depends on the target:

- **.NET 10**, with `WebApplication`: from the line that failed. A mapping's comes out of its `Map…` call, a
  registration's out of its `AddSystemWebApplication` call.
- **.NET Framework 4.8**, with `WebHostBuilder`: a registration's comes out of `Build()`, which runs
  `ConfigureServices`. A mapping's comes out of `Start()` or `Run()`, which run `Configure`: not out of the mapping's
  line, and not out of `Build()`. ASP.NET Core also logs it, as `Application startup exception`, and writes it to the
  console. With `CaptureStartupErrors(true)` the host starts all the same, and answers every request with 500 instead,
  with a page that, outside the Development environment, says only `An error occurred while starting the
  application.` The log and the console have the error.

A mapping checks what it is given in the order below, and throws at the first check that fails: the checks before it
have passed. [Starting and stopping](starting-and-stopping.md#what-a-mapping-does-in-order) has the same order.

**The arguments:**

1. `The path must start with '/' and, unless it is '/', not end with one.` (`ArgumentException`). A path that doesn't
   start with `/` gets ASP.NET Core's own `The path in 'value' must start with '/'.` (`ArgumentException`) instead, as
   the string becomes a `PathString`. Pass `/`, or a path such as `/legacy`, with no slash at its end.
2. `Call services.AddSystemWeb(), or services.AddSystemWebApplication(), before mapping a classic ASP.NET application.`
   (`InvalidOperationException`).
3. `No request could reach the classic ASP.NET application at {path}: the one at {earlier}, mapped before it, takes
   every request under {earlier}. Map each path once, a nested path before its parent, and / last.`
   (`InvalidOperationException`). See [mapping](mapping.md#several-applications-and-their-order).
4. `No classic ASP.NET application is registered as "{name}". Call services.AddSystemWebApplication before mapping it.`
   (`InvalidOperationException`), from `MapSystemWebApplication`. Names are case-sensitive: `shop` and `Shop` are two
   names. A service provider that doesn't support keyed services fails here, with an exception of its own.
5. Whatever `configure` throws, such as `An application needs one thread at least.` (`ArgumentOutOfRangeException`)
   for a `MaxConcurrentThreads` below 1. Then `The application's physical path is required.` (`ArgumentException`), if
   `configure` has left no folder: pass the folder, or set `PhysicalPath` in `configure`.
6. `The application's UploadReadAheadSize can't be negative.` (`ArgumentOutOfRangeException`).
7. `The application's folder {PhysicalPath} does not exist.` (`DirectoryNotFoundException`). `{PhysicalPath}` is the
   full path the folder was resolved to, ending in a backslash. A relative path is resolved against the process's
   current directory, not the content root: pass an absolute path. See
   [getting started](getting-started.md#the-applications-folder).
8. `Not a way for an application to recycle.` (`ArgumentOutOfRangeException`), for a `Recycling` value that isn't one
   of the three. An integrated application has its folder checked here instead; see below.
9. Under `Overlapped` only, a warm-up URL: `The classic ASP.NET application at {VirtualPath} can't warm up with a URL
   that names a user: its requests carry no credentials.`, or `The classic ASP.NET application at {VirtualPath} can't
   warm up with {url}: that is neither a path, which starts with '/', nor an http or https URL of the application's, or
   is below one of its HiddenSegments.` (`ArgumentException`, parameter `WarmUpUrls`). Under `OnChange` and `Never` the
   warm-up URLs are neither checked nor used. See [recycling](recycling.md#overlapped).

A registered application has its path and name checked as it is registered, and the rest, from step 5 on, at its first
mapping that requests can reach. Registering checks, in order:

- `The path must start with '/' and, unless it is '/', not end with one.` (`ArgumentException`), or ASP.NET Core's
  `The path in 'value' must start with '/'.`, as in step 1.
- `The application's name is required.` (`ArgumentException`).
- `A classic ASP.NET application is registered as {name} already.` (`ArgumentException`). Each name may be registered
  once. Names are case-sensitive.

**The `systemweb` folder.** The first mapping in the process starts the .NET Framework side, from the `systemweb` folder
beside the host. See [deployment](deployment.md#how-systemweb-gets-there).

- `Alethic.AspNetCore.SystemWeb.Shim.dll is not in a systemweb folder beside the application; looked in {folders}.
  Building or publishing an application that references the Alethic.AspNetCore.SystemWeb package puts it there; an
  application deployed by hand needs its systemweb folder too.` (`FileNotFoundException`). Deploy the `systemweb`
  folder with the host.
- `{file} is version {actual}, but this Alethic.AspNetCore.SystemWeb.dll is version {expected}. Both come from the same
  package; redeploy the application's systemweb folder.` (`InvalidOperationException`). The folder comes from another
  version of the package than the host's: deploy it again, from the same build as the host.

**The .NET Framework runtime**, on .NET 10, which loads it into the host's process:

- **On an operating system other than Windows,** the first mapping throws: System.Web runs nowhere else. Run the host
  on Windows, with .NET Framework 4.8 ([getting started](getting-started.md#what-you-need)).
- `This process runs with CET hardware shadow stacks, which the .NET Framework runtime that Alethic.AspNetCore.SystemWeb
  loads is not compatible with. Set <CetCompat>false</CetCompat> in the application's project file. The
  Alethic.AspNetCore.SystemWeb package does this by default; something has set it back.` (`InvalidOperationException`).
  Something in the build has set `CetCompat` to `true`: take that out, or set it to `false` in the host's project file.
- `{what} failed: 0x{hr}` (`InvalidOperationException`), where `{what}` is `CLRCreateInstance`,
  `ICLRMetaHost::GetRuntime`, `ICLRRuntimeInfo::GetInterface`, `ICLRRuntimeHost::Start` or
  `ICLRRuntimeHost::ExecuteInDefaultAppDomain`. Windows could not load or start the .NET Framework runtime in the
  process. The machine needs .NET Framework 4.8 ([getting started](getting-started.md#what-you-need)); which cause gives
  which code is untested.

On both targets:

- `Starting the System.Web bridge failed: 0x{hr}.` (`InvalidOperationException`). The .NET Framework side could not
  start. Its own error is in the log as `Bootstrap failed.`, with the reason as the entry's exception, or on standard
  error if it failed before it could reach the log.

**One mode per process**, on .NET Framework. A process runs either external applications, as many as it maps, or one
integrated application. See [hosting modes](hosting-modes.md#one-mode-per-process).

- `A process starts one integrated application, once, and this one already has: start it again in a new process.`
- `The process has started an integrated application, so it can't run another: give each its own process, or map them
  all with MapSystemWeb.`
- `An integrated application must be the only classic ASP.NET application of its process, which has already started
  another: give each its own process, or map them all with MapSystemWeb.`

Each is an `InvalidOperationException`, and says what to do.

**The application**, which a mapping starts with `StartImmediately`, the default:

- `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}. The log has the details.`
  (`InvalidOperationException`). The log has ASP.NET's own error, as the exception of the .NET Framework side's
  `ASP.NET could not initialize the application in AppDomain {id} (host {token}).`: code in `App_Code` that
  doesn't compile, say, or a `web.config` that doesn't parse. Fix the application. With `StartImmediately` off, the host
  starts all the same, and the application's requests get the error instead; see
  [starting and stopping](starting-and-stopping.md#startimmediately).
- `Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed: 0x{hr}. The log has the details.`
  (`InvalidOperationException`). The log has the .NET Framework side's `Creating the ASP.NET AppDomain for {vp} at {pp}
  failed.`, with the reason as its exception. The known cause is partial trust, such as `<trust level="Medium" />`: the
  AppDomain then can't load the library, and the exception is a `SecurityException`. Partial trust isn't supported, in
  either mode. Set the application to full trust.

**An integrated application** (.NET Framework only). See
[hosting modes](hosting-modes.md#what-integrated-hosting-refuses).

- `The application's folder {PhysicalPath} has the host's own folder {host} in it, whose assemblies and settings would
  be served. Give the application a folder of its own, such as Path.Combine(AppContext.BaseDirectory, "site").`
  (`ArgumentException`).
- `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}. The log has the details.` The
  .NET Framework side's error in the log names the cause. Besides those of any application, above, an integrated one
  has these:
  - An assembly that only the application's `bin` has, which the error names. An integrated application loads its
    assemblies from the host's folder only: reference the assembly from the host's project, so that the build puts it
    there. See [hosting modes](hosting-modes.md#one-project-an-application-that-is-its-own-host).
  - `The application asks for {level} trust, and the host runs in full trust. Map it with MapSystemWeb, which gives it
    an AppDomain of its own.` Partial trust fails with `MapSystemWeb` too, though: set the application to full trust.
  - `The application asks for the legacy CAS model, which the host doesn't have. Map it with MapSystemWeb, which gives
    it an AppDomain of its own.` The legacy CAS model with `MapSystemWeb` is untested.
  - `The application asks for the cache provider {provider}, which ASP.NET takes only for an AppDomain it creates. Map
    it with MapSystemWeb, which gives it one.`
  - `The targetFramework of httpRuntime, '{value}', is not a version.` Give `targetFramework` a version, such as `4.8`.
- `Starting the ASP.NET application for {VirtualPath} at {PhysicalPath} failed: 0x{hr}. The log has the details.`
  (`InvalidOperationException`). The log's `Starting the ASP.NET application for {vp} at {pp} in the host's AppDomain
  failed.` has the reason, as its exception. One is `System.Web was used in the host before the application was mapped,
  and has started without it. Map the application before the host uses anything in System.Web.`
- `The ASP.NET application for {VirtualPath} at {PhysicalPath} ended as it started. Does its start-up unload its
  AppDomain?` (`InvalidOperationException`). Its start-up code unloads its AppDomain, with
  `HttpRuntime.UnloadAppDomain()` say, which an integrated application can't come back from. Take that call out of its
  start-up.

## Requests get 503

The library answers 503 itself in these cases. Its 503s have no body and no `Retry-After` header. Whether middleware
before the mapping can replace them is untested.

- **An AppDomain could not be created.** The request that tried gets 500. The others get 503 until 5 seconds after the
  attempt, and then the next request tries again. The log has the Error `Creating the ASP.NET AppDomain for
  {VirtualPath} at {PhysicalPath} failed; requests get 503 for the next {Seconds} s.`, and the .NET Framework side's
  `Creating the ASP.NET AppDomain for {vp} at {pp} failed.`, with the reason as its exception. Fix the application.
- **ASP.NET could not initialize the application** once the host had started, as for a `web.config` that doesn't
  parse: after a recycle, say, or at the first request with `StartImmediately` off. The first request gets ASP.NET's
  error. The others get 503 until 5 seconds after the attempt. The log has the Warning `ASP.NET could not initialize
  the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it unloads the
  AppDomain, which it does after the first; then requests get 503 until {Seconds} s after this attempt, rather than
  each creating another AppDomain.` The .NET Framework side's `ASP.NET could not initialize the application in
  AppDomain {id} (host {token}).` has ASP.NET's reason, as its exception. Fix the application.
- **Three AppDomains in a row began to unload as they were created.** Requests get 503 for 5 seconds. The log has the
  Warning `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} began to unload as it was created {Count}
  times in a row, so requests get 503 for the next {Seconds} s. Does the application's start-up change its bin,
  App_Code, App_Browsers or web.config, or unload its AppDomain?` Stop the application's start-up from changing what
  ASP.NET watches, or from unloading its AppDomain.
- **The last AppDomain is still registered under the application's app ID.** A request waits up to 10 seconds for it
  to go, then requests get 503 until it has. The log has the Information `The last ASP.NET AppDomain for {VirtualPath}
  at {PhysicalPath} is still registered under app ID {AppId}; waiting up to {Seconds} s for it to go.`, then the
  Warning `The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} was still registered under app ID {AppId}
  after {Seconds} s, so no new one was created; requests get 503 until it goes.` It is rare: an AppDomain left by an
  earlier host in the same process, say, which ASP.NET keeps while it waits out changes to its files, for as long as
  `waitChangeNotification` and `maxWaitChangeNotification` say.
- **The wait queue is full.** The log has the Warning `Requests to the ASP.NET application for {VirtualPath} at
  {PhysicalPath} get 503, as {Count} wait for a thread already, as many as its appRequestQueueLimit lets wait. Do its
  pages wait for something that doesn't come?`, at most once a minute. Find what the pages wait for, or raise
  `MaxConcurrentThreads`, or `appRequestQueueLimit` in `web.config`. See [threads](threads.md#the-wait-queue).
- **The host is stopping.** Requests that reach the mapping then get 503.

ASP.NET itself answers 503, with the file's content, while an `App_Offline.htm` takes the application offline.
[Recycling](recycling.md#app_offlinehtm-in-each-mode) says when one does, in each mode. Under `Overlapped` the log then
says `The application for {VirtualPath} at {PhysicalPath} is to be offline, so its ASP.NET AppDomain unloads before
another is there.`

## Requests wait

- **The application has all the threads it may have.** The log has the Warning `Requests to the ASP.NET application
  for {VirtualPath} at {PhysicalPath} wait, as it has all {Count} threads it may have at once: see
  MaxConcurrentThreads. Do its pages wait for something that doesn't come?`, at most once a minute. Find what the pages
  wait for, or raise `MaxConcurrentThreads`. See [threads](threads.md#maxconcurrentthreads).
- **.NET Framework's thread pool is short of threads.** What follows an `await`, and the tasks that pages start, run on
  that pool, which adds threads slowly. The log has the Warning `What is queued to the .NET Framework thread pool has
  waited over a second for a thread: ...`, at most once a minute. An application whose pages wait for such tasks can
  raise the pool's minimum with `ThreadPool.SetMinThreads` in its `Application_Start`. That holds for the whole
  process, for every application in it. See [threads](threads.md#the-net-framework-thread-pool).
- **The application is being created.** With `StartImmediately` off, or after a recycle under `OnChange`, requests wait
  for the new AppDomain. A process creates one AppDomain at a time, for all its applications, so one application's
  slow start-up delays another's. Under `Overlapped` the last AppDomain serves meanwhile, and after 60 seconds the log
  has the Warning `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} has waited {Seconds} s for its turn,
  and the last one serves until it is there: ASP.NET creates them one at a time, and is still at another
  application's.` See [recycling](recycling.md#one-creation-at-a-time).

## 500 with an empty body

ASP.NET's own 500s have its error page, and the log has their error, at most once a minute for each application, as the
exception of the Error `The ASP.NET application for {VirtualPath} at {PhysicalPath} failed on {Method} {Path}, and
answered {Status}: {Count} since the last of these lines.` One with no body is the library's:

- **An AppDomain could not be created.** The request that tried gets 500, and the next ones 503 for 5 seconds. See
  [Requests get 503](#requests-get-503).
- **The request could not be handed to ASP.NET.** The log has the Error `The request to {Path} could not be handed to
  the ASP.NET application for {VirtualPath} at {PhysicalPath}; it is answered with 500.`, with the exception.
- **ASP.NET's response could not be written**, before any of it had gone out. The log has the Error `Writing ASP.NET's
  response to {Path} failed; it is answered with 500.`, with the exception.
- **The first part of the request's body could not be read**, for a reason other than the client or the server's
  limits: a stream that middleware put in place of the body failed, say. ASP.NET never got the request. The log has the
  Error `Reading the body of the request to {Path} before ASP.NET got the request failed, so it is answered with 500.`,
  with the exception. See [request bodies](request-bodies.md#when-reading-fails).

## An endpoint gets ASP.NET's 404

A mapping takes every request under its path, and ASP.NET answers them all, 404s included.

- **Endpoints under a mapped path** (.NET 10), such as `MapGet`, controllers and Razor Pages, answer only if
  `app.UseRouting()` and `app.UseEndpoints(_ => { })` come before the mapping. Without them, the application gets the
  endpoint's requests too, and answers them with 404. With `/` mapped, that is every endpoint.
- **Middleware added after a mapping** sees none of its requests. Add it before the mapping.

See [mapping](mapping.md#beside-aspnet-core-endpoints-and-middleware).

## An overlapped recycle never takes over

The application's new files are in place, but the old AppDomain goes on serving. The log has an Error that says so:
`A new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} could not take over, so the last one goes on serving, as
it was; another attempt follows in {Seconds} s.`, or, if the old one has gone meanwhile, `A new ASP.NET AppDomain for
{VirtualPath} at {PhysicalPath} could not take over. The last one no longer serves, so the next request creates
another.` The attempts follow 5 seconds apart at first, twice as far apart each time, and at most a minute apart.

The Error's exception says why:

- `It answered {url} with {status}. The log has the error, if ASP.NET reported one.` A warm-up URL failed. The .NET
  Framework side's `The request for {url} that AppDomain {id} was to warm up with failed.` may have ASP.NET's error,
  as its exception. Fix the page, or the warm-up URLs.
- `ASP.NET could not initialize the application. The log has the details.` The .NET Framework side's `ASP.NET could not
  initialize the application in AppDomain {id} (host {token}).` has ASP.NET's own error, as its exception.
- `{undone} in a row began to unload as they came up. Does the application's start-up change its bin, App_Code,
  App_Browsers or web.config, or unload its AppDomain?`
- `An earlier one is still registered under app ID {AppId}.`
- `Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed: 0x{hr}. The log has the details.`
  ASP.NET could not create the AppDomain, as for an application set to partial trust. The .NET Framework side's
  `Creating the ASP.NET AppDomain for {vp} at {pp} failed.` has the reason, as its exception.

Fix what the exception names. The next attempt, at the time the Error gives, takes the fix up.

Or the new AppDomain is slow, and these Warnings say why:

- `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} has waited {Seconds} s for its turn, and the last one
  serves until it is there: ASP.NET creates them one at a time, and is still at another application's.`
- `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still being created after {Seconds} s, and the last
  one serves until it is there, for {Limit} s at most. Does the application's start-up wait for something that one
  holds?` After 5 minutes the last one unloads, and requests wait for the new one: `The new ASP.NET AppDomain for
  {VirtualPath} at {PhysicalPath} is still being created after {Seconds} s, so the last one unloads, as it may hold what
  the new one waits for. Requests wait until that is there.`
- `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still warming up after {Seconds} s, and the last one
  serves until it has. Does it wait for something that one holds?`
- `The application for {VirtualPath} at {PhysicalPath} recycles over and over: ASP.NET was to unload {Count} AppDomains
  in a row within {Settled} s of their taking over, so the next starts in {Seconds} s. Does the application's
  Application_End change its bin, App_Code, App_Browsers or web.config, or delete a folder?`

Or the application doesn't overlap at all. The .NET Framework side's Warning `The application in AppDomain {id}
recycles as with OnChange, not Overlapped: its web.config turns on compilation's optimizeCompilations, with which a new
AppDomain would get the code of the one still serving.` means its `web.config` turns on `optimizeCompilations`. Turn it
off for the application to overlap.

See [recycling](recycling.md#overlapped).

## The host stopped by itself

- **An integrated application ended.** The log has the Critical `The ASP.NET application for {VirtualPath} at
  {PhysicalPath} is ending, and can't start again in this process, so the host is stopping. The log has ASP.NET's
  reason.` An integrated application can't recycle: whatever ends it, `HttpRuntime.UnloadAppDomain()` say, stops the
  host. Whatever runs the process must start it again. See [hosting modes](hosting-modes.md#integrated) and
  [deployment](deployment.md#running-as-a-windows-service).
- **An integrated application could not start at its first request**, with `StartImmediately` off. The log has the
  Error `Starting the ASP.NET application for {VirtualPath} at {PhysicalPath} in the host's AppDomain failed.`, or
  ASP.NET's error and the Warning `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath},
  and answers its requests with the error until it ends the application, which stops the host.` Then the host stops.
  The causes are those of [an integrated application](#the-host-doesnt-start) that fails as the host starts.

## Static files are stale

On HTTP.sys, clients get a static file as it was, after it has changed or gone. HTTP.sys's kernel cache keeps the
responses ASP.NET marks as cacheable, which static files are, and serves them as they were for up to a day: nothing
takes them out sooner. Set `EnableResponseCaching` to `false` in the HTTP.sys options, on both targets. See
[servers](servers.md#httpsys).

## A response header is missing

The log has the Warning `Dropped the {Header} header, which Kestrel refused, from the response to {Path}: {Reason}`.
Kestrel takes only ASCII in response header values, and drops a header with anything else: a non-ASCII file name in
`Content-Disposition`, say, or a non-ASCII cookie value. The value itself is never logged.

On .NET 10, have Kestrel send such values in UTF-8:

```csharp
// .NET 10
builder.WebHost.ConfigureKestrel(options => options.ResponseHeaderEncodingSelector = _ => Encoding.UTF8);
```

This goes before `builder.Build()`, with `using System.Text;` and `using Microsoft.AspNetCore.Hosting;`. Kestrel 2.3,
on .NET Framework, has no such setting: encode the value in the application. See
[responses](responses.md#status-line-and-headers).

## Uploads fail

The status the client gets says what refused the body. Where ASP.NET had the request by then, the application's read
of the body throws an `HttpException` with that status and the message below. Unless the application catches it,
ASP.NET's error page goes out with the status. Where ASP.NET didn't have the request yet, the server answers itself,
with an empty body.

- **413**: the body is larger than the server's `MaxRequestBodySize`, 30,000,000 bytes by default. The read throws
  `The request's body is larger than the server takes, whose limit is Kestrel's MaxRequestBodySize.` Raise the limit in
  the server's options.
- **500**, with `Maximum request length exceeded.`: the body is larger than `maxRequestLength`, in the application's
  `<httpRuntime>`, 4,096 KB by default. Raise it in `web.config`.
- **408**: the client sends the body more slowly than Kestrel's `MinRequestBodyDataRate`: 240 bytes a second, after
  5 seconds, by default. The read throws `The client sends the request's body too slowly for the server, whose limit is
  Kestrel's MinRequestBodyDataRate.` See [slow clients](request-bodies.md#slow-clients-and-timeouts).
- **400**: the client broke off, or sent a body the server can't read. The read throws `The client has gone, or has
  sent something malformed, before the end of the request's body.`
- **500**, with `The server could not read the request's body. Its log has the details.`: reading failed for another
  reason, such as a stream that middleware put in place of the body. The log has the Error `Reading the body of the
  request to {Path} failed.`, or `Reading the body of the request to {Path} for ASP.NET failed; the application's read
  throws HttpException 500.`

Both size limits apply: raise both for larger uploads, as [request bodies](request-bodies.md#size-limits) shows. On
HTTP.sys, its own `MaxRequestBodySize`, in the options of `UseHttpSys`, takes the place of Kestrel's; what a client
over it gets is untested.

## Responses are cut short on HTTP.sys

This is a known issue: on HTTP.sys, a response can be cut short when the application leaves part of the request's body
unread, or when middleware before the mapping has put a stream of its own in place of the body, as `EnableBuffering`
does. Until it is fixed, have the application read the whole body, and don't replace the body stream before the
mapping. See [servers](servers.md#httpsys).

## Connections are reset while the host is busy

On .NET Framework, Kestrel 2.3 may reset a connection while the host is busy, as when applications start and keep the
thread pool waiting. It does so when it can't see within 5 seconds that a response has gone out, as its
`MinResponseDataRate` asks. Clients see the connection reset.

```csharp
// .NET Framework 4.8
.UseKestrel(options => options.Limits.MinResponseDataRate = null)
```

Setting `MinResponseDataRate` to `null` stops that: put this line in place of `.UseKestrel()` in getting-started's
`Program.cs`. But then Kestrel no longer gives up on clients that read slowly, or not at all, and the host has no
protection from them.

## Connections to `localhost` take 2 seconds

On Windows, a connection to a loopback port that nothing listens on takes about 2 seconds to be refused. A client of
`localhost` tries IPv6's `::1` first, so it pays that for each new connection when the host listens on IPv4's
`127.0.0.1` alone. Have the host listen on both, as `http://localhost:5000` does, or have the client use `127.0.0.1`.

## Windows users aren't signed in

`User.Identity.Name` and `LOGON_USER` are empty, or a page that refuses anonymous users answers 401 and the browser
doesn't sign in. The host signs Windows users in, not the application: IIS's `<windowsAuthentication>` isn't read.

- **On .NET 10**, sign them in with ASP.NET Core's Negotiate handler on Kestrel, or with HTTP.sys.
- **On .NET Framework 4.8**, use HTTP.sys: Kestrel 2.3 can't sign Windows users in.
- **Where the application decides who must sign in**, its 401 needs a challenge with it, or the browser never signs
  in. HTTP.sys adds one with `AllowAnonymous = true`. On Kestrel, add the middleware that challenges whenever the
  application answers 401.
- **A user the host signs in another way**, with a cookie or a JWT, say, is anonymous to ASP.NET.

[Windows sign-in and client certificates](sign-in-and-certificates.md) shows a host for each case.

## Error details show to every client

`customErrors mode="RemoteOnly"`, ASP.NET's default, shows an error's details to local clients only. Behind a reverse
proxy on the host's machine, every request is local, unless the host applies the proxy's headers. Have the host apply
what the proxy's `X-Forwarded-*` headers say, before every mapping, and only for requests from the proxy: see
[reverse proxies](reverse-proxies.md).

## Code that looks for IIS goes wrong

Code that checks whether it runs under IIS takes its other path here. `SERVER_SOFTWARE` is
`Alethic.AspNetCore.SystemWeb`, `APPL_MD_PATH` is the app ID rather than a `/LM/W3SVC/…` path, and
`HttpRuntime.UsingIntegratedPipeline` is `false`. APIs that need IIS's integrated pipeline throw
`PlatformNotSupportedException`, most with System.Web's message `This operation requires IIS integrated pipeline
mode.`: `Response.Headers` and `Server.TransferRequest` among them. See
[the request](the-request.md#code-that-checks-for-iis), and [the classic pipeline](the-request.md#the-classic-pipeline)
for what to use instead.

## Known issues

- **Responses cut short on HTTP.sys**, when the application leaves part of the request's body, or when middleware has
  replaced the body stream, as `EnableBuffering` does. See
  [above](#responses-are-cut-short-on-httpsys).
- **An `UpdatePanel`'s redirects**, for a registered application at another path than its own root. A redirect in a
  partial postback names the application's own root, and the `Global.asax` that corrects other redirects can't reach
  it, as it is in the response's body by then. See
  [registered applications](registered-applications.md#what-the-application-must-do).
- **Files over 2 GB.** System.Web sends a file over 2 GB, or from an offset past 2 GB, only under IIS: here the request
  fails. This is untested. See [responses](responses.md#files).
- **Non-ASCII response header values on Kestrel 2.3**, which has no setting to send them. Such a header is dropped. See
  [above](#a-response-header-is-missing).
