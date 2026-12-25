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
5. **The operating system,** on .NET 10. One other than Windows, a `PlatformNotSupportedException`, before anything of
   the application's is looked at: `System.Web runs only on Windows.`
6. **`configure` runs.** A `MaxConcurrentThreads` below 1 throws as `configure` sets it, with an
   `ArgumentOutOfRangeException`: `An application needs one thread at least.` So does a `Threads` that is neither
   `Dedicated` nor `ThreadPool`: `Not a way to run an application's requests.` And a `MinPoolThreads` below 0 or above
   32767: `A thread pool's minimum can't be negative.`, or `A thread pool has 32767 threads at most.` Then a
   `PhysicalPath` that is empty, or only white space, is refused, with an `ArgumentException`: `The application's
   physical path is required.`
7. **`UploadReadAheadSize`.** A negative one, an `ArgumentOutOfRangeException`:
   `The application's UploadReadAheadSize can't be negative.`
8. **`MinPoolThreads` with `Dedicated`.** A `MinPoolThreads` other than 0, with `Threads` at `Dedicated`, an
   `InvalidOperationException`:

   `The ASP.NET application for {VirtualPath} can't have a MinPoolThreads of {MinPoolThreads} with its Threads at
   Dedicated: the option has the thread pool start threads for pages that run on it, and the application's run on
   dedicated threads. Set its Threads to ThreadPool, or leave MinPoolThreads at 0.`

   ([Threads and concurrency](threads.md#the-thread-pools-minimum))
9. **`Threads`, on .NET 10.** `ThreadPool` in a 32-bit process, an `InvalidOperationException`:

   `The ASP.NET application for {VirtualPath} can't have its Threads at ThreadPool in a 32-bit process: .NET Framework
   commits all the stack of a .NET 10 thread that enters it, 1.5 MB, and some 550 of them take all the address space.
   Leave its Threads at Dedicated, whose threads have half a megabyte, or run the host as a 64-bit process.`
10. **The host's values** ([Values from the host](values.md)), each with an `ArgumentException`:
    - in `RequestValues`, an empty name, or a name without a function:

      `A request value for the classic ASP.NET application at {VirtualPath} has an empty name.`, or `The request value
      "{name}" for the classic ASP.NET application at {VirtualPath} is null: give it a function, which may return null
      for a request without the value.`
    - in `ApplicationValues`, an empty name, one under which ASP.NET or the .NET Framework keeps an AppDomain's own data
      or settings, or one that begins with `.`, since those are kept for ASP.NET's own:

      `An application value for the classic ASP.NET application at {VirtualPath} has an empty name.`, `The application
      value "{name}" for the classic ASP.NET application at {VirtualPath} can't be given: ASP.NET or the .NET Framework
      keeps an AppDomain's own data or settings under that name.`, or `The application value "{name}" for the classic
      ASP.NET application at {VirtualPath} can't be given: names that begin with "." are kept for ASP.NET's own.`
    - in `ApplicationValues`, a value that can't cross, which BinaryFormatter can't serialize, or needs it on a .NET 10
      host that hasn't turned it on: `The application value "{name}" for the classic ASP.NET application at
      {VirtualPath} …`, which says why ([When a value can't cross](values.md#when-a-value-cant-cross)).
11. **The folder.** One that doesn't exist, a `DirectoryNotFoundException`:
    `The application's folder {PhysicalPath} does not exist.`
12. **`Recycling`:**
    - one that is none of the three, with an `ArgumentOutOfRangeException`:
      `Not a way for an application to recycle.`;
    - under `Overlapped`, the warm-up URLs ([Recycling](recycling.md#warm-up-urls)).
13. **`Threads` and Kestrel's inline scheduling.** `ThreadPool` where Kestrel runs a request's code on the thread that
    read it, an `InvalidOperationException`. On .NET Framework, with `ApplicationSchedulingMode` at `Inline`:

    `The ASP.NET application for {VirtualPath} can't have its Threads at ThreadPool, as Kestrel's
    ApplicationSchedulingMode is Inline: its pages would run on Kestrel's I/O threads, and one that waits for its client
    to take what it writes would wait for the thread it holds. Leave ApplicationSchedulingMode at Default, or the
    application's Threads at Dedicated.`

    On .NET 10, with `UnsafePreferInlineScheduling` in the options of `UseSockets`:

    `The ASP.NET application for {VirtualPath} can't have its Threads at ThreadPool, as Kestrel's sockets have
    UnsafePreferInlineScheduling on: its pages would run on the threads that read their requests, and one that waits for
    more of its request's body would wait for the thread it holds. Leave UnsafePreferInlineScheduling off, or the
    application's Threads at Dedicated.`

    A server of another kind, or one that wraps Kestrel, isn't checked
    ([Threads and concurrency](threads.md#inline-scheduling)).
14. **The .NET Framework side starts,** once per process:
    - The `systemweb` folder is found, or a `FileNotFoundException`:

      `Alethic.AspNetCore.SystemWeb.Shim.dll is not in a systemweb folder beside the application; looked in
      {folders}. Building or publishing an application that references the Alethic.AspNetCore.SystemWeb package puts
      it there; an application deployed by hand needs its systemweb folder too.`
    - Its version is checked, or an `InvalidOperationException`:

      `{file} is version {actual}, but this Alethic.AspNetCore.SystemWeb.dll is version {expected}. Both come from
      the same package; redeploy the application's systemweb folder.`
    - On .NET 10, CET shadow stacks are checked, with an `InvalidOperationException`:

      `This process runs with CET hardware shadow stacks, which the .NET Framework runtime that
      Alethic.AspNetCore.SystemWeb loads is not compatible with. Set <CetCompat>false</CetCompat> in the
      application's project file. The Alethic.AspNetCore.SystemWeb package does this by default; something has set it
      back.`

      Then the .NET Framework runtime is started. If a step of that fails, it throws an `InvalidOperationException`,
      `{what} failed: 0x{hr}`, where `{what}` names the step.
    - On both targets, the side itself starts, or an `InvalidOperationException`:
      `Starting the System.Web bridge failed: 0x{hr}.`
15. **`MinPoolThreads`, on .NET 10,** with `ThreadPool`: .NET 10's thread pool gets the minimum, unless it has a higher
    one, as far as its maximum lets it, and the host begins to watch whether the pool keeps what is queued to it
    waiting. A pool that keeps a lower minimum is logged, as a Warning, and the mapping goes on. On .NET Framework the
    pool gets it once ASP.NET has come up for the application
    ([Threads and concurrency](threads.md#the-thread-pools-minimum)).
16. **The app ID** is taken, and logged at Information ([App IDs](#app-ids)):

    `{VirtualPath} at {PhysicalPath} is ASP.NET application {AppId}.`
17. **With `StartImmediately`,** the first AppDomain is created ([below](#startimmediately)).

- **A mapping refused before step 14 starts nothing.** From step 14 on, the .NET Framework side has started, and it
  stays for the life of the process, whatever fails after it. A `systemweb` folder that isn't found is looked for again
  by the next mapping.
- **A registered application is checked in two places:** its name and path when it is registered
  ([One application at several paths](registered-applications.md#register-it-then-map-it)), and steps 5 to 17 at its
  first mapping. One that is never mapped is never started, and never checked further.
- **Set options in `configure` only,** and leave them as they are after it: the library reads some of them again later,
  as an AppDomain is created or the host stops.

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
- **An application in partial trust fails it too,** as its AppDomain refuses the library, with a
  `NotSupportedException`:

  `The ASP.NET application for {VirtualPath} at {PhysicalPath} is in partial trust, which isn't supported: its
  AppDomain refuses the library. Its trust level must be Full.`

  The .NET Framework side's Error in the log has the refusal as its exception
  ([web.config settings](web-config.md#trust)):

  `The ASP.NET AppDomain for {vp} at {pp} (host {token}) is in partial trust, which isn't supported: it refuses the
  library.`
- **So does an AppDomain that can't be created otherwise,** with an `InvalidOperationException`:

  `Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed: 0x{hr}. The log has the details.`

  The .NET Framework side's Error in the log has the reason as its exception:

  `Creating the ASP.NET AppDomain for {vp} at {pp} failed.`
- **So do new AppDomains that begin to unload as they are created,** three in a row, with an
  `InvalidOperationException`:

  `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} began to unload as it was created {Count} times in a
  row. Does the application's start-up change its bin, App_Code, App_Browsers or web.config, or unload its AppDomain?`

  A deployment that is still writing to any of these as the host starts can cause it too.
- **An application whose last AppDomain is still registered with ASP.NET** after 10 s starts without one. That is rare:
  an earlier host in the same process left it, say, for an application on the same folder and virtual path. Requests get
  503 until it has gone, and the next one then creates the AppDomain. The table
  [below](#a-broken-application-after-start) has what the log says.
- **Several applications start one after another,** as a process creates one AppDomain at a time
  ([Mapping an application](mapping.md#several-applications-and-their-order)): the host's start takes as long as all
  of their creations, and one application's slow start-up code delays the next.

Choosing:

- **On:** the server listens only once each application has its first AppDomain, except in the rare case above, on both
  targets, and a broken application fails the host's start, where it is seen at once.
- **Off** starts the host sooner, and the first request to each application waits for its AppDomain. A broken
  application then shows only in its answers ([below](#a-broken-application-after-start)).

Nothing requests a page as the host starts, under `Overlapped` either: the warm-up URLs are for recycles. So a host that
listens has its applications' AppDomains, except in that rare case, but `Application_Start` runs only at each
application's first request. There is no API to ask whether an application is up, for a health check say.

## A broken application after start

This is what an application does when something is wrong after its start, or at its first request with
`StartImmediately` off:

| What is wrong | What clients get | What the log has |
| --- | --- | --- |
| a page that doesn't compile | for that page, ASP.NET's own compiler error, with 500, until it is fixed | nothing of the library's |
| `App_Code` that doesn't compile | ASP.NET's error page, with 500, for every request, until it is fixed | Warning: `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it unloads the AppDomain.` |
| a `web.config` that doesn't parse | ASP.NET's error page, with 500, for the first request; 503 for the others until 5 s after the attempt; then the next request tries again | Warning: `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it unloads the AppDomain, which it does after the first; then requests get 503 until {Seconds} s after this attempt, rather than each creating another AppDomain.` |
| an application set to partial trust, or an AppDomain that can't be created otherwise | 500 for the request that tried; 503 for the others until 5 s after the attempt; then the next request tries again | Error: `Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed; requests get 503 for the next {Seconds} s.`, after the .NET Framework side's Error with the reason; for partial trust, the host's Error has the `NotSupportedException` that says so |
| start-up code that changes `bin`, `App_Code`, `App_Browsers` or `web.config`, or unloads the AppDomain, so that three new AppDomains in a row begin to unload as they are created | 503 until 5 s after the third | Warning: `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} began to unload as it was created {Count} times in a row, so requests get 503 for the next {Seconds} s. Does the application's start-up change its bin, App_Code, App_Browsers or web.config, or unload its AppDomain?` |
| the application's last AppDomain still registered with ASP.NET, which is rare | the request waits up to 10 s; then 503 until that one has gone | Information: `The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still registered under app ID {AppId}; waiting up to {Seconds} s for it to go.`, then Warning: `The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} was still registered under app ID {AppId} after {Seconds} s, so no new one was created; requests get 503 until it goes.` |

- **Requests hold no thread** while the application is broken.
- **The library's own 500s and 503s,** those that aren't ASP.NET's error page, have an empty body and no `Retry-After`
  header.
- **Under `Overlapped`,** a recycle that fails never reaches clients: the old copy goes on serving
  ([Recycling](recycling.md#when-a-new-copy-fails)).

[Troubleshooting](troubleshooting.md#requests-get-503) has what to do about each.

## The application ending itself

An application that calls `HttpRuntime.UnloadAppDomain()` recycles as its `Recycling` option says, under `Never` too
([Recycling](recycling.md#recycling-on-demand)). After an `idleTimeout` in its `web.config`, its AppDomain unloads, and
the next request starts another. The new AppDomain has the same app ID.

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

- **When.** The library stops its applications once the server has stopped taking requests, all of them at once. On .NET
  10, that is before the host signals `ApplicationStopped`, unless a `WebHostBuilder` built it or it never started.
  Unless `HostOptions.ServicesStopConcurrently` is on, it is also before the `StoppedAsync` of a hosted service
  registered before `AddSystemWeb`, whose token may say by then that the host's time is up. So what an application waits
  for as it stops has to be let go earlier, on `ApplicationStopping` say.
- **A host that is disposed of without having stopped** stops them then, in the same way. That goes for one that fails
  to start once its applications have, for a port that is taken say: `Run` disposes of it before it throws. A mapping on
  a .NET 10 `WebApplication` throws before `Run`, though ([above](#where-its-exceptions-come-out)), so the applications
  mapped before it stop only if the program disposes of the `WebApplication` itself, as `await using` does. Disposing of
  a host that has stopped does nothing more to them.
- **With one thread in `Run` and another that calls `StopAsync`**, `Run` returns only once the applications have
  stopped, or their `ShutdownTimeout` has passed, so the process may end after it. On .NET 10 so does `StopAsync`,
  whatever else stops the host, unless a `WebHostBuilder` built it. The `StopAsync` of such a host, and .NET
  Framework's, returns at once if something has begun to stop the host before, Ctrl+C say. So there, what needs the
  applications stopped goes after `Run`.
- **In order.** For each application, its requests finish, its registered objects stop, `Application_End` runs, and its
  AppDomains unload.
- **The two timeouts add up.** The host's own comes first: `HostOptions.ShutdownTimeout` on .NET 10, which is 30 s by
  default, and `UseShutdownTimeout` on .NET Framework, which is 5 s by default. It bounds the server's requests. Then
  each application's `ShutdownTimeout`, 30 s by default, bounds its stop, an AppDomain still being created included.
  With the defaults, the two come to 60 s on .NET 10, and 35 s on .NET Framework. A service has only so long to stop:
  [Running as a Windows service](deployment.md#running-as-a-windows-service) says what that means.
- **`Timeout.InfiniteTimeSpan`** as `ShutdownTimeout` waits as long as the application takes, and so does anything over
  `int.MaxValue` milliseconds, some 24.8 days: `TimeSpan.MaxValue`, say. Zero, or a negative value other than the first,
  starts the application's stop and doesn't wait for it.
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
