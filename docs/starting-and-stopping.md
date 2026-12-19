# Starting, failing and stopping

By default an application starts as the host builds its pipeline, before the server takes requests: the mapping creates
its first AppDomain, and throws if the application can't start. When the host stops, the library stops each application
once the server has stopped: its requests finish, `Application_End` runs, and its AppDomains unload.

## What a mapping does, in order

A mapping checks, and starts, in this order. Each step throws as it says, and the steps after it don't run.

1. **The path.** A string that doesn't start with `/` is refused by ASP.NET Core as it becomes a `PathString`, with an
   `ArgumentException`: `The path in 'value' must start with '/'.` The library refuses one that ends with `/`, other
   than `/` itself, with an `ArgumentException`:

   `The path must start with '/' and, unless it is '/', not end with one.`

   An empty path means `/`.
2. **The services.** Without `AddSystemWeb` or `AddSystemWebApplication`, an `InvalidOperationException`:

   `Call services.AddSystemWeb(), or services.AddSystemWebApplication(), before mapping a classic ASP.NET application.`
3. **That requests can reach it.** A mapping after one at `/`, or after one at its own path or a parent of it on the
   same pipeline, gets no request, and throws an `InvalidOperationException`:

   `No request could reach the classic ASP.NET application at {path}: the one at {earlier}, mapped before it, takes
   every request under {earlier}. Map each path once, a nested path before its parent, and / last.`

   [Mapping an application](mapping.md#several-applications-and-their-order) says how to order them.
4. **The name,** for `MapSystemWebApplication`. A name nobody registered, an `InvalidOperationException`:

   `No classic ASP.NET application is registered as "{name}". Call services.AddSystemWebApplication before mapping it.`

   A registered application's first mapping goes on with the steps below. Its later mappings stop here: they get the
   application the first one started.
5. **`configure` runs.** A `MaxConcurrentThreads` below 1 throws as `configure` sets it, with an
   `ArgumentOutOfRangeException`: `An application needs one thread at least.` Then a `PhysicalPath` that is empty, or
   only white space, is refused, with an `ArgumentException`: `The application's physical path is required.`
6. **`UploadReadAheadSize`.** A negative one, an `ArgumentOutOfRangeException`:
   `The application's UploadReadAheadSize can't be negative.`
7. **The folder.** One that doesn't exist, a `DirectoryNotFoundException`:
   `The application's folder {PhysicalPath} does not exist.`
8. **What the mode checks:**
   - an external application, a `Recycling` that is none of the three, with an `ArgumentOutOfRangeException`:
     `Not a way for an application to recycle.`;
   - under `Overlapped`, the warm-up URLs ([Recycling](recycling.md#warm-up-urls));
   - an integrated application (.NET Framework only), a folder that has the host's own in it
     ([External and integrated hosting](hosting-modes.md#what-integrated-hosting-refuses)).
9. **The .NET Framework side starts,** once per process:
   - The `systemweb` folder is found, or a `FileNotFoundException`:

     `Alethic.AspNetCore.SystemWeb.Shim.dll is not in a systemweb folder beside the application; looked in {folders}.
     Building or publishing an application that references the Alethic.AspNetCore.SystemWeb package puts it there; an
     application deployed by hand needs its systemweb folder too.`
   - Its version is checked, or an `InvalidOperationException`:

     `{file} is version {actual}, but this Alethic.AspNetCore.SystemWeb.dll is version {expected}. Both come from the
     same package; redeploy the application's systemweb folder.`
   - On .NET 10, CET shadow stacks are checked, with an `InvalidOperationException`:

     `This process runs with CET hardware shadow stacks, which the .NET Framework runtime that
     Alethic.AspNetCore.SystemWeb loads is not compatible with. Set <CetCompat>false</CetCompat> in the application's
     project file. The Alethic.AspNetCore.SystemWeb package does this by default; something has set it back.`

     Then the .NET Framework runtime is started. If a step of that fails, it throws an `InvalidOperationException`,
     `{what} failed: 0x{hr}`, where `{what}` names the step.
   - On both targets, the side itself starts, or an `InvalidOperationException`:
     `Starting the System.Web bridge failed: 0x{hr}.`
10. **One mode per process,** on .NET Framework: an integrated application and any other in one process are refused
    ([External and integrated hosting](hosting-modes.md#one-mode-per-process) has the messages).
11. **The app ID** is taken, and logged at Information ([App IDs](#app-ids)):

    `{VirtualPath} at {PhysicalPath} is ASP.NET application {AppId}.`
12. **With `StartImmediately`,** the first AppDomain is created, or the integrated application started
    ([below](#startimmediately)).

- **A mapping refused before step 9 starts nothing.** From step 9 on, the .NET Framework side has started, and it stays
  for the life of the process, whatever fails after it. A `systemweb` folder that isn't found is looked for again by
  the next mapping.
- **A registered application is checked in two places:** its name and path when it is registered
  ([One application at several paths](registered-applications.md#register-it-then-map-it)), and steps 5 to 12 at its
  first mapping. One that is never mapped is never started, and never checked further.
- **Set options in `configure` only,** and leave them as they are after it: the library reads some of them again later,
  as an AppDomain is created or the host stops.
- **On an operating system other than Windows,** a .NET 10 host's first mapping throws.

## Where its exceptions come out

| Host | A mapping's exception | A registration's exception |
| --- | --- | --- |
| .NET 10, `WebApplication` | the `Map…` line, before the server listens | the `AddSystemWebApplication` line |
| .NET Framework 4.8, `WebHostBuilder` | `Run()` or `Start()`, as `Configure` runs as the host starts | `Build()`, which runs `ConfigureServices` |

On .NET Framework, ASP.NET Core writes the mapping's exception to the console, as
`Application startup exception: {exception}`, and logs it at Critical, before `Run()` throws it. With
`CaptureStartupErrors(true)`, it does both, but `Run()` throws nothing: the host starts, and answers every request with
500 and an error page. Outside the Development environment, that page says only
`An error occurred while starting the application.`

In a .NET 10 host with a `Startup` class, ASP.NET Core runs `Configure` as the host starts, as on .NET Framework, so the
mapping's exception comes out of `Run()` or `StartAsync()`.

[Troubleshooting](troubleshooting.md#the-host-doesnt-start) has each message with what to do about it, and the
[API reference](api.md#exceptions) lists them all.

## `StartImmediately`

```csharp
app.MapSystemWeb("/", @"C:\sites\legacy", options => options.StartImmediately = false);
```

On both targets, this has the application start at its first request instead of at the mapping.

- **On,** the default: the mapping creates the application's first AppDomain, before the server takes requests. That
  runs the application's `PreApplicationStartMethod` and `AppInitialize` code. `Application_Start` comes at the first
  request either way.
- **Off:** the first request creates the AppDomain, and the requests that come meanwhile wait for it, without holding a
  thread.

With it on:

- **An application ASP.NET can't initialize fails the mapping,** an `App_Code` that doesn't compile say, or a
  `web.config` that doesn't parse, with an `InvalidOperationException`:

  `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}. The log has the details.`

  The .NET Framework side's Error in the log has ASP.NET's own, as its exception:

  `ASP.NET could not initialize the application in AppDomain {id} (host {token}).`
- **An AppDomain that can't be created fails it too,** as for an application that asks for partial trust, which can't
  load the library, with an `InvalidOperationException`:

  `Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed: 0x{hr}. The log has the details.`

  The .NET Framework side's Error in the log has the reason as its exception, a `SecurityException` for partial trust:

  `Creating the ASP.NET AppDomain for {vp} at {pp} failed.`

  For an integrated application, both messages begin `Starting the ASP.NET application for …` instead.
- **Several applications start one after another,** as a process creates one AppDomain at a time
  ([External and integrated hosting](hosting-modes.md#external)): the host's start takes as long as all of their
  creations, and one application's slow start-up code delays the next.

Choosing:

- **On:** the server listens only once each application has its first AppDomain, on both targets, and a broken
  application fails the host's start, where it is seen at once.
- **Off** starts the host sooner, and the first request to each application waits for its AppDomain. A broken
  application then shows only in its answers ([below](#a-broken-application-after-start)), and an integrated one stops
  the host at its first request
  ([External and integrated hosting](hosting-modes.md#what-integrated-hosting-refuses)).

Nothing requests a page as the host starts, under `Overlapped` either: the warm-up URLs are for recycles. So a host that
listens has its applications' AppDomains, but `Application_Start` runs only at each application's first request. There
is no API to ask whether an application is up, for a health check say.

## A broken application after start

This is what an external application does when something is wrong after its start, or at its first request with
`StartImmediately` off:

| What is wrong | What clients get | What the log has |
| --- | --- | --- |
| a page that doesn't compile | for that page, ASP.NET's own compiler error, with 500, until it is fixed | nothing of the library's |
| `App_Code` that doesn't compile | ASP.NET's error page, with 500, for every request, until it is fixed | Warning: `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it unloads the AppDomain.` |
| a `web.config` that doesn't parse | ASP.NET's error page, with 500, for the first request; 503 for the others until 5 s after the attempt; then the next request tries again | Warning: `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it unloads the AppDomain, which it does after the first; then requests get 503 until {Seconds} s after this attempt, rather than each creating another AppDomain.` |
| an AppDomain that can't be created, as for an application that asks for partial trust | 500 for the request that tried; 503 for the others until 5 s after the attempt; then the next request tries again | Error: `Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed; requests get 503 for the next {Seconds} s.`, after the .NET Framework side's Error with the reason |
| start-up code that changes `bin`, `App_Code`, `App_Browsers` or `web.config`, or unloads the AppDomain, so that three new AppDomains in a row begin to unload as they are created | 503 until 5 s after the third | Warning: `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} began to unload as it was created {Count} times in a row, so requests get 503 for the next {Seconds} s. Does the application's start-up change its bin, App_Code, App_Browsers or web.config, or unload its AppDomain?` |
| the application's last AppDomain still registered with ASP.NET, which is rare | the request waits up to 10 s; then 503 until that one has gone | Information: `The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still registered under app ID {AppId}; waiting up to {Seconds} s for it to go.`, then Warning: `The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} was still registered under app ID {AppId} after {Seconds} s, so no new one was created; requests get 503 until it goes.` |

- **Requests hold no thread** while the application is broken.
- **The library's own 500s and 503s,** those that aren't ASP.NET's error page, have an empty body and no `Retry-After`
  header.
- **Under `Overlapped`,** a recycle that fails never reaches clients: the old copy goes on serving
  ([Recycling](recycling.md#when-a-new-copy-fails)).
- **An integrated application** that ASP.NET can't initialize at its first request answers it with ASP.NET's error, and
  then stops the host ([External and integrated hosting](hosting-modes.md#what-integrated-hosting-refuses)). One that
  fails to start at all answers its first request with 500, and stops the host too, with the Error
  `Starting the ASP.NET application for {VirtualPath} at {PhysicalPath} in the host's AppDomain failed.`

[Troubleshooting](troubleshooting.md#requests-get-503) has what to do about each.

## The application ending itself

- **An external application** that calls `HttpRuntime.UnloadAppDomain()` recycles as its `Recycling` option says,
  under `Never` too ([Recycling](recycling.md#recycling-on-demand)). After an `idleTimeout` in its `web.config`, its
  AppDomain unloads, and the next request starts another. The new AppDomain has the same app ID.
- **An integrated application** that ends stops the host, as nothing can start it again in that process
  ([External and integrated hosting](hosting-modes.md#integrated)).

## Stopping the host

```csharp
// .NET 10
using System;
using Microsoft.Extensions.Hosting;
// ...
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(60));
// ...
app.MapSystemWeb("/", @"C:\sites\legacy", options => options.ShutdownTimeout = TimeSpan.FromSeconds(60));
```

```csharp
// .NET Framework 4.8
new WebHostBuilder()
    .UseKestrel()
    .UseShutdownTimeout(TimeSpan.FromSeconds(60))
    // ...
    .Configure(app => app.MapSystemWeb("/", @"C:\sites\legacy",
        options => options.ShutdownTimeout = TimeSpan.FromSeconds(60)))
    .Build()
    .Run();
```

Each gives the server 60 s to finish its requests, and then each application 60 s to stop. The .NET 10 lines go in
the `Program.cs` of [A .NET 10 host](getting-started.md#a-net-10-host), which has the other usings they need. The .NET
Framework ones go in the `Main` of [A .NET Framework 4.8 host](getting-started.md#a-net-framework-48-host), whose usings
have `System`, for `TimeSpan`, and `Microsoft.AspNetCore.Hosting`, for `UseShutdownTimeout`.

- **When.** The library stops its applications once the server has stopped taking requests, all of them at once.
- **In order.** For each application, its requests finish, its registered objects stop, `Application_End` runs, and its
  AppDomains unload.
- **The two timeouts add up.** The host's own comes first: `HostOptions.ShutdownTimeout` on .NET 10, which is 30 s by
  default, and `UseShutdownTimeout` on .NET Framework, which is 5 s by default. It bounds the server's requests. Then
  each application's `ShutdownTimeout`, 30 s by default, bounds its stop, an AppDomain still being created included.
  With the defaults, the two come to 60 s on .NET 10, and 35 s on .NET Framework. A service has only so long to stop:
  [Running as a Windows service](deployment.md#running-as-a-windows-service) says what that means.
- **`Timeout.InfiniteTimeSpan`** as `ShutdownTimeout` waits as long as the application takes. Zero, or a negative
  value other than that, starts the application's stop and doesn't wait for it.
- **The log**, for each application, says first, at Information, how many calls into ASP.NET were still running, if
  any were, and how long it waits for them:

  `Stopping the ASP.NET application for {VirtualPath} at {PhysicalPath} with {Count} call(s) into ASP.NET still
  running; waiting up to {Timeout} for its AppDomains to unload.`

  Then, at Information, how long the stop took:

  `ASP.NET for {VirtualPath} at {PhysicalPath} stopped in {Elapsed} ms.`

  Or, as a Warning, what was still there when the time was up: an AppDomain still being created,

  `An ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} was still being created after {Timeout}; it will unload
  once created.`

  or, for each AppDomain still loaded, what kept it, as far as the host can see:

  `The ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) did not unload within {Timeout}: ASP.NET had
  not begun to unload it.`

  `The ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) did not unload within {Timeout}: ASP.NET
  began to unload it {Seconds} s before, and {Count} call(s) into it were still running.` Those are requests, whose
  pages may wait for something that doesn't come.

  `The ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) did not unload within {Timeout}: ASP.NET
  began to unload it {Seconds} s before, and with no call into it running, waits for requests of its own to end,
  asynchronous ones say.`
- **An AppDomain whose change ASP.NET is still waiting out,** as `httpRuntime`'s `waitChangeNotification` has it, goes
  only once that wait is over, which may be after the timeout (untested).
- **Requests that wait for a thread** ([Threads and concurrency](threads.md#maxconcurrentthreads)) still run if the
  host's timeout lets them. Those it cuts off don't run at all.
- **Reading on.** After a response, the library reads on what the application left of a request's body, so that the
  client sees the response
  ([Request bodies](request-bodies.md#what-the-application-leaves-unread)). Once the host stops, it does so for 5 s at
  most.

## App IDs

ASP.NET runs each AppDomain of an application under its app ID, and keeps what it compiles for the application in
Temporary ASP.NET Files by it. The library gives each application one:

- **The form** is `SystemWeb/`, 8 hexadecimal digits made from the application's folder, and the virtual path in lower
  case: `SystemWeb/3f2a9c1e/legacy` for `/legacy`, and `SystemWeb/3f2a9c1e` for `/`. ASP.NET names each AppDomain after
  it, with a number and a time, as in `SystemWeb/3f2a9c1e-1-134420516048215187`.
- **It stays the same** for the same folder and virtual path, whatever the case of either, across recycles and
  restarts. So ASP.NET uses again what it compiled before.
- **A second application** on the same folder and virtual path, in the same process at the same time, gets `-2` after
  the digits, as in `SystemWeb/3f2a9c1e-2/legacy`; a third, `-3`.
- **It never begins with `/LM/`,** as IIS's do: WCF would take that for IIS.
- **The log has it** at Information, as the application is mapped:
  `{VirtualPath} at {PhysicalPath} is ASP.NET application {AppId}.`
- **It is freed** when the application stops, or fails to start, for the next application on the same folder and
  virtual path.

[Deployment](deployment.md#compiled-output-and-app-ids) says what that means for Temporary ASP.NET Files.
