# API reference

The library's whole public surface: two methods that register, two that map, the options a mapping takes, the ways an
application can recycle and the threads its requests can run on. The other chapters say when to use each. This one says
exactly what each does, what it refuses, and when.

## The surface

The same on both targets: [`AddSystemWeb`](#addsystemweb) and [`AddSystemWebApplication`](#addsystemwebapplication),
which register; [`MapSystemWeb`](#mapsystemweb) and [`MapSystemWebApplication`](#mapsystemwebapplication), which map;
[`SystemWebApplicationOptions`](#systemwebapplicationoptions); [`SystemWebRecycling`](#systemwebrecycling); and
[`SystemWebThreads`](#systemwebthreads).

Nothing else is public: the library has no interfaces, events or exception types of its own.

The `Add…` methods extend `IServiceCollection`, and are in its namespace, `Microsoft.Extensions.DependencyInjection`.
The `Map…` methods extend `IApplicationBuilder`, and are in its namespace, `Microsoft.AspNetCore.Builder`.
`SystemWebApplicationOptions`, `SystemWebRecycling` and `SystemWebThreads` are in `Alethic.AspNetCore.SystemWeb`. A host
that names one of them, as `options.Recycling = SystemWebRecycling.Overlapped` does, needs
`using Alethic.AspNetCore.SystemWeb;`. A `configure` lambda that sets only other options needs nothing more, as the
compiler infers the type of its parameter.

## Registering

### `AddSystemWeb`

`IServiceCollection AddSystemWeb(this IServiceCollection services)`

Adds what the mappings need, and returns `services`. Call it before mapping. Calling it again, or after
`AddSystemWebApplication`, which adds the same, adds nothing more.

- **On .NET 10** it also widens Kestrel's HTTP/2 connection window, unless the host sets a size other than Kestrel's
  default. See [servers](servers.md#the-http2-connection-window).
- **The applications log** through the host's logging. See [logging](logging.md).
- **They stop with the host**, once its server has stopped taking requests, or as the host is disposed of, if that
  comes first: all of them together, each within its [`ShutdownTimeout`](#shutdowntimeout). See
  [starting and stopping](starting-and-stopping.md#stopping-the-host).

### `AddSystemWebApplication`

`IServiceCollection AddSystemWebApplication(this IServiceCollection services, string name, PathString virtualPath,
string physicalPath, Action<SystemWebApplicationOptions>? configure = null)`

Registers the application in `physicalPath` as `name`, for [`MapSystemWebApplication`](#mapsystemwebapplication) to map
at one path or at several, and adds what `AddSystemWeb` adds. Returns `services`. Nothing starts until the
application's first mapping.

- **`name`**: the application's own, among the host's applications. Names are case-sensitive: `shop` and `Shop` are two
  applications.
- **`virtualPath`**: the application's own root, `/` or a path such as `/shop`, with no slash at its end. It is what
  `Request.ApplicationPath` says, and what ASP.NET makes the application's URLs from, wherever it is mapped.
- **`physicalPath`**: the application's folder, with its `web.config` and `bin`. Pass an absolute path. It is checked
  at the first mapping, not here.
- **`configure`**: sets the application's [options](#systemwebapplicationoptions). It runs once, at the first mapping.

It checks, in this order, and throws `ArgumentException`:

1. `The path must start with '/' and, unless it is '/', not end with one.`, for `virtualPath`.
2. `The application's name is required.`, for `name`.
3. `A classic ASP.NET application is registered as {name} already.`, for `name`.

On .NET 10 these come out of the call. On .NET Framework they come out of `Build()`, which runs `ConfigureServices`.

The host's service provider must support keyed services, as ASP.NET Core's own does on both targets. A host that has
put another provider in its place needs one that does.

Two names are two applications, each with AppDomains of its own, even on the same folder and path. See
[registered applications](registered-applications.md#register-it-then-map-it).

## Mapping

What holds for both methods:

- **They extend `IApplicationBuilder`** and return it, so calls chain. A mapping is middleware: at `/` it ends the
  pipeline, and at any other path it is a branch of it.
- **A mapping takes every request under its path.** ASP.NET answers each, 404s included, and nothing added to the
  pipeline after the mapping sees it. So map a nested path before its parent, and `/` last. See
  [mapping](mapping.md#several-applications-and-their-order).
- **When it runs:** on .NET 10, with `WebApplication`, inside the call; on .NET Framework, with `WebHostBuilder`, as the
  host starts, in `Start()` or `Run()`. Its exceptions come out there. See
  [starting and stopping](starting-and-stopping.md#where-its-exceptions-come-out).
- **What it does:** it checks what it is given, starts the .NET Framework side if it is the first in the process, and,
  unless [`StartImmediately`](#startimmediately) is off, creates the application's first AppDomain.
  [Starting and stopping](starting-and-stopping.md#what-a-mapping-does-in-order) has the steps in order, and
  [Exceptions](#exceptions) below has what each can throw.

### `MapSystemWeb`

`IApplicationBuilder MapSystemWeb(this IApplicationBuilder app, PathString virtualPath, string physicalPath,
Action<SystemWebApplicationOptions>? configure = null)`

Serves the application in `physicalPath` at `virtualPath`, in AppDomains of its own. Each call is an application of its
own, with its own AppDomains, session state, cache and app ID, even on a folder that another call maps too.

- **`app`**: the pipeline. `AddSystemWeb` or `AddSystemWebApplication` must have been called on its services.
- **`virtualPath`**: `/`, or a path such as `/legacy`, with no slash at its end. ASP.NET makes the application's URLs
  from it, so it should be the whole of the path at which the browser sees the application. See
  [mapping](mapping.md#the-path).
- **`physicalPath`**: the application's folder, with its `web.config` and `bin`. A relative path is resolved against the
  process's current directory, not the content root: pass an absolute path, such as
  `Path.Combine(AppContext.BaseDirectory, "site")`.
- **`configure`**: sets the application's [options](#systemwebapplicationoptions). It runs once, inside the mapping, and
  may set `PhysicalPath` in place of `physicalPath`.

### `MapSystemWebApplication`

`IApplicationBuilder MapSystemWebApplication(this IApplicationBuilder app, PathString path, string name)`

Serves the application registered as `name` at `path`, which may be any path, whatever the application's own root.
Mapped at several paths, it is still one application, with one AppDomain, session state and cache. Its first mapping
that requests can reach runs its `configure`, checks its folder and starts it. A mapping that no request could reach is
refused before it starts anything.

Each request reaches the application at its own root, as from a proxy. The host's own `X-Forwarded-Prefix`,
`X-Forwarded-For`, `X-Forwarded-Host` and `X-Forwarded-Proto` headers take the place of any the client sent. See
[registered applications](registered-applications.md#what-the-application-gets).

- **`path`**: `/`, or a path such as `/apps/shop`, with no slash at its end.
- **`name`**: the name the application is registered under, case-sensitive.

## `SystemWebApplicationOptions`

A mapping makes the options of its application, and runs `configure` on them once. Set them there, and only there:
what changes them later, through an object kept from `configure` say, has no defined effect. The lists and the
dictionaries can't be replaced, only changed in place: `Clear()` them, `Add` to them, or `Remove` from them in
`configure`.

### `PhysicalPath`

`string`. Defaults to the `physicalPath` the application is mapped or registered with.

The application's folder, with its `web.config` and `bin`. A relative path is resolved against the process's current
directory, not the content root, and a Windows service's current directory is `C:\Windows\System32`: pass an absolute
path. See [getting started](getting-started.md#the-applications-folder).

**Checked** at the mapping, after `configure`: an empty or blank one throws `ArgumentException`, and a folder that
doesn't exist `DirectoryNotFoundException`.

### `DefaultDocuments`

`IList<string>`, get-only: change the list in place, in `configure`, with `Insert`, `Add`, `Remove` or `Clear()`.
Defaults to `Default.aspx`, `Default.htm`, `index.htm` and `index.html`.

The documents served for a request to a folder, in order of preference: the first that exists is served. It takes the
place of IIS's `defaultDocument`, which nothing reads here. See [mapping](mapping.md#folders-and-default-documents).

**Never checked.**

### `HiddenSegments`

`IList<string>`, get-only: change the list in place, in `configure`, with `Insert`, `Add`, `Remove` or `Clear()`.
Defaults to `bin`, `App_Code`, `App_GlobalResources`, `App_LocalResources`, `App_WebReferences`, `App_Data` and
`App_Browsers`.

Path segments never served, at any depth, compared without regard to case: a request for one gets 404. It takes the
place of IIS's request filtering, without which the classic pipeline would serve the assemblies in `bin`. See
[mapping](mapping.md#hidden-segments).

**Never checked.**

### `StartImmediately`

`bool`. Defaults to `true`.

Whether to create the application's first AppDomain as the mapping runs, rather than at the first request. An
application that ASP.NET can't initialize then fails the mapping, as does one whose new AppDomains begin to unload as
they are created, three in a row. One whose last AppDomain, an earlier host's in the process say, is still registered
with ASP.NET after 10 seconds starts without one. Creating an AppDomain runs the application's
`PreApplicationStartMethod` and `AppInitialize` code; `Application_Start` runs at its first request either way. What
creates the next AppDomain, after a recycle, is up to [`Recycling`](#recycling). See
[starting and stopping](starting-and-stopping.md#startimmediately).

**Never checked.**

### `Recycling`

[`SystemWebRecycling`](#systemwebrecycling). Defaults to `OnChange`.

What a change to the application's files does to the AppDomain it runs in. See [recycling](recycling.md).

**Checked** at the mapping: a value that is none of the three throws `ArgumentOutOfRangeException`.

### `WarmUpUrls`

`IList<string>`, get-only: change the list in place, in `configure`, with `Insert`, `Add`, `Remove` or `Clear()`.
Defaults to `/`.

Under `Overlapped` only: what a new AppDomain is asked for, in order, before it takes over, which it does once it has
answered each without an error. Each is a path within the application, its root being `/`, or a whole `http` or `https`
URL of the application's, such as `https://www.example.com/start.aspx`. Under `OnChange` and `Never` the warm-up URLs
are not used. See [recycling](recycling.md#warm-up-urls).

**Checked** at the mapping, under `Overlapped` only: an entry that is neither throws `ArgumentException`, and so does a
URL that names a user, or is below one of the `HiddenSegments`.

### `Threads`

[`SystemWebThreads`](#systemwebthreads). Defaults to `Dedicated`.

Which threads run the application's requests in ASP.NET: dedicated threads, or the host's thread pool. See
[threads](threads.md#where-application-code-runs).

**Checked** as it is set, inside `configure`: a value that is neither `Dedicated` nor `ThreadPool` throws
`ArgumentOutOfRangeException`, which comes out of the mapping. With `ThreadPool`, the mapping also throws
`InvalidOperationException` in a 32-bit .NET 10 host, and where the server is Kestrel and runs a request's code on the
thread that read it: with `ApplicationSchedulingMode.Inline` on .NET Framework, or with `UnsafePreferInlineScheduling`
for its sockets on .NET 10. With `Dedicated`, it throws `InvalidOperationException` for a
[`MinPoolThreads`](#minpoolthreads) other than 0.

### `MaxConcurrentThreads`

`int`. Defaults to 100 per processor the process may run on, but no more than 500 in a 32-bit process.

The most threads the application's requests run on at once, in one AppDomain. A request holds one while its code runs or
waits, until it ends or first awaits. With all of them taken, the next requests wait, as many as the application's
`appRequestQueueLimit` lets wait, and the rest get 503. With [`ThreadPool`](#systemwebthreads) it counts threads of the
host's thread pool: it bounds how many of the AppDomain's requests are in ASP.NET at once, and those that wait for their
turn hold none. Raise [`MinPoolThreads`](#minpoolthreads) along with it. See
[threads](threads.md#maxconcurrentthreads).

**Checked** as it is set, inside `configure`: a value below 1 throws `ArgumentOutOfRangeException`, which comes out of
the mapping.

### `MinPoolThreads`

`int`. Defaults to 0, which leaves the pool alone.

How many worker threads the host's thread pool starts without delay, for an application with
[`ThreadPool`](#systemwebthreads): more than the most of its pages that block at once, and room for the server and the
rest. The pool, and so its minimum, is the process's: the most that an application asks for holds for all of them, until
the process ends, and a higher minimum that the pool has already stays. On .NET 10 the pool has it as the application is
mapped; on .NET Framework, once ASP.NET has come up for an application on the thread pool, and again each time it comes
up after that. No maximum is raised for it: below a lower maximum the pool starts as many threads as it may have, and
the log says that it keeps a lower minimum. See [threads](threads.md#the-thread-pools-minimum).

**Checked** as it is set, inside `configure`: a value below 0 or above 32767 throws `ArgumentOutOfRangeException`,
which comes out of the mapping. At the mapping, a value other than 0 with `Threads` at `Dedicated` throws
`InvalidOperationException`.

### `UploadReadAheadSize`

`int`. Defaults to 49152, which is also IIS's `uploadReadAheadSize`.

How many bytes of a request's body to read before ASP.NET gets the request. The rest it reads as the client sends it.
With `0`, an application can answer before the client has sent any of the body. With more than the longest body, up
to 1 GB, ASP.NET gets every request whole, and a client that sends slowly holds no thread, but each body is all in
memory. The server's `MaxRequestBodySize` applies either way. See [request bodies](request-bodies.md#read-ahead).

**Checked** at the mapping: a negative value throws `ArgumentOutOfRangeException`.

### `ShutdownTimeout`

`TimeSpan`. Defaults to 30 seconds.

How long to wait, when the host stops, for the application's requests to finish and its AppDomains to unload, one still
being created included. `Timeout.InfiniteTimeSpan` waits as long as that takes, and so does anything over `int.MaxValue`
milliseconds, some 24.8 days: `TimeSpan.MaxValue`, say. Zero, or another negative value, starts the stop and doesn't
wait for it. See [starting and stopping](starting-and-stopping.md#stopping-the-host).

**Never checked.**

### `ApplicationValues`

`IDictionary<string, object?>`, get-only: change it in place, in `configure`, with its indexer, `Add`, `Remove` or
`Clear()`. Defaults to empty.

Values from the host for the application, which it finds in each of its AppDomains' data, with
`AppDomain.CurrentDomain.GetData(name)`, from `Application_Start` on: the library publishes them as it creates each
AppDomain, before any request, a warm-up's included. A `PreApplicationStartMethod`, or `AppInitialize` in `App_Code`,
runs before then, and doesn't see them. A `null` value publishes nothing. Each AppDomain gets its own copies, as for
[`RequestValues`](#requestvalues), but BinaryFormatter serializes a value once, at the mapping. The mapping copies the
dictionary: what changes it later does nothing. Names are compared ordinally. See
[values from the host](values.md#application-values).

**Checked** at the mapping, with `ArgumentException`: an empty name; a name under which ASP.NET or the .NET Framework
keeps an AppDomain's own data or settings, which is `APPBASE`, `APP_CONFIG_FILE`, `APP_CONFIG_BLOB`, `APP_NAME`,
`BINPATH_PROBE_ONLY`, `CACHE_BASE`, `CODE_DOWNLOAD_DISABLED`, `DEV_PATH`, `DISALLOW_APP`, `DISALLOW_APP_BASE_PROBING`,
`DISALLOW_APP_REDIRECTS`, `DYNAMIC_BASE`, `FORCE_CACHE_INSTALL`, `LICENSE_FILE`, `PRIVATE_BINPATH`, `SHADOW_COPY_DIRS`,
`LOADER_OPTIMIZATION`, `TargetFrameworkName`, `IgnoreSystemPolicy`, `APP_CONTEXT_BASE_DIRECTORY`, `DataDirectory`,
`ASPNET_TARGETFRAMEWORK`, `REGEX_DEFAULT_MATCH_TIMEOUT`, `ALLOW_LOCALDB_IN_PARTIAL_TRUST`, `ASP.NET Domain Trace`,
`ConfigurationBuilders.IgnoreLoadFailure`, or `System.Data.DataSetDefaultAllowedTypes`; a name that begins with `.`,
since those are kept for ASP.NET's own; and a value that can't cross, as for `RequestValues`. As each AppDomain is
created: a value that it can't deserialize, or a name that the application's start-up code has given data of its own,
fails the creation. An application that ASP.NET could not initialize gets none of the values, so none can fail there. A
value that can't be deserialized fails nothing either while an `App_Offline.htm` takes the application offline.

### `RequestValues`

`IDictionary<string, Func<HttpContext, object?>>`, get-only: change it in place, in `configure`, with its indexer, `Add`,
`Remove` or `Clear()`. Defaults to empty.

Values from the host for each request, which the application finds in the request's `HttpContext.Items`, under their
names. Each function is given the host's `HttpContext`, and runs once for each request that goes to ASP.NET, in the
mapping's middleware, before the request's body is read; not for what the middleware answers itself, nor for a warm-up
request. One that returns `null` puts nothing in `Items`. The application gets a copy of each value: the library copies
a `string`, `bool`, `char`, `sbyte`, `byte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong`, `float`, `double`,
`decimal`, `DateTime`, `DateTimeOffset`, `TimeSpan`, `Guid` or `byte[]` itself, by its exact type, and BinaryFormatter
anything else, whose type must load in the application's AppDomain, and which on .NET 10 the host must turn on. The
mapping copies the dictionary: what changes it later does nothing. Names are compared ordinally. See
[values from the host](values.md).

**Checked** at the mapping: an empty name, or a name with a `null` function, throws `ArgumentException`. At each
request, in the middleware: what a function throws comes out of the middleware, and so does `InvalidOperationException`
for a value that can't cross. A value that the application's AppDomain can't deserialize fails its request with 500,
unless ASP.NET answers the request itself, as it could not initialize the application, or found an `App_Offline.htm`.

## `SystemWebRecycling`

What a change to an application's files does to the AppDomain it runs in. [Recycling](recycling.md) has the detail of
each.

- **`OnChange`** (0), the default: ASP.NET recycles the application, as under IIS. After a change to `web.config`,
  `Global.asax`, `bin` or `App_Code`, say, it unloads the AppDomain once its requests have finished, and the next
  request starts another. See [recycling](recycling.md#onchange).
- **`Overlapped`** (1): as `OnChange`, but the old AppDomain goes on serving while a new one starts and answers the
  [`WarmUpUrls`](#warmupurls). Then the new one takes over. A new one that fails never serves. See
  [recycling](recycling.md#overlapped).
- **`Never`** (2): nothing, until the process restarts. ASP.NET watches none of the application's files. See
  [recycling](recycling.md#never).

## `SystemWebThreads`

Which threads run an application's requests in ASP.NET, until an asynchronous page or handler first awaits: what follows
an `await` runs on .NET Framework's thread pool either way. [Threads](threads.md) has the detail of each.

- **`Dedicated`** (0), the default: dedicated threads, which the library keeps for calls into ASP.NET and runs nothing
  else on. All the process's applications share them. A page that blocks holds one of them, and holds up nothing else;
  the thread pool needs no tuning. See [threads](threads.md#where-application-code-runs).
- **`ThreadPool`** (1): the host's thread pool, as under IIS. A request runs on the server's thread that brings it, with
  nothing handed over, or, if it has waited for something first, on another of the pool's. On a .NET 10 host the pool is
  .NET 10's, not .NET Framework's. A page that blocks holds a thread that the server and other requests need too, so the
  application gives the pool a minimum of threads above the most pages that block at once, with
  [`MinPoolThreads`](#minpoolthreads). See [threads](threads.md#threadpool).

## Exceptions

What the methods throw, in the order they check. On .NET 10, with `WebApplication`, each comes out of the call. On
.NET Framework, with `WebHostBuilder`, the `Add…` methods' come out of `Build()`, and the `Map…` methods' out of
`Start()` or `Run()`.

1. **ASP.NET Core's own `ArgumentException`**, as a string that doesn't start with `/` is made a `PathString`, before
   the library has it: `The path in 'value' must start with '/'.`
2. **`ArgumentException`**, for `virtualPath`, or `path` in `MapSystemWebApplication`, from all three methods that take
   one: `The path must start with '/' and, unless it is '/', not end with one.`
3. **`ArgumentException`**, for `name`, from `AddSystemWebApplication`: `The application's name is required.`
4. **`ArgumentException`**, for `name`, from the same: `A classic ASP.NET application is registered as {name}
   already.`
5. **`ArgumentNullException`**, for `app`, from the `Map…` methods.
6. **`InvalidOperationException`**, from the `Map…` methods: `Call services.AddSystemWeb(), or
   services.AddSystemWebApplication(), before mapping a classic ASP.NET application.`
7. **`InvalidOperationException`**, from the `Map…` methods: `No request could reach the classic ASP.NET application at
   {path}: the one at {earlier}, mapped before it, takes every request under {earlier}. Map each path once, a nested
   path before its parent, and / last.`
8. **`InvalidOperationException`**, from `MapSystemWebApplication`: `No classic ASP.NET application is registered as
   "{name}". Call services.AddSystemWebApplication before mapping it.` Names are case-sensitive. A service provider
   without keyed services fails here instead, with an exception of its own.

The rest come from a mapping, or from the first mapping of a registered application that requests can reach:

9. **`PlatformNotSupportedException`**, on .NET 10, on an operating system other than Windows, before anything of the
   application's is looked at: `System.Web runs only on Windows.`
10. **Whatever `configure` throws**, such as `ArgumentOutOfRangeException`, for `value`: `An application needs one
    thread at least.`, `Not a way to run an application's requests.`, `A thread pool's minimum can't be negative.`, or
    `A thread pool has 32767 threads at most.`
11. **`ArgumentException`**, for `physicalPath`: `The application's physical path is required.`
12. **`ArgumentOutOfRangeException`**, for `options`: `The application's UploadReadAheadSize can't be negative.`
13. **`InvalidOperationException`**, for an application with `Dedicated` and a `MinPoolThreads` other than 0: `The
    ASP.NET application for {VirtualPath} can't have a MinPoolThreads of {MinPoolThreads} with its Threads at
    Dedicated: the option has the thread pool start threads for pages that run on it, and the application's run on
    dedicated threads. Set its Threads to ThreadPool, or leave MinPoolThreads at 0.`
14. **`InvalidOperationException`**, on .NET 10, for an application with `ThreadPool` in a 32-bit process: `The ASP.NET
    application for {VirtualPath} can't have its Threads at ThreadPool in a 32-bit process: .NET Framework commits all
    the stack of a .NET 10 thread that enters it, 1.5 MB, and some 550 of them take all the address space. Leave its
    Threads at Dedicated, whose threads have half a megabyte, or run the host as a 64-bit process.`
15. **`ArgumentException`**, for `options`: `A request value for the classic ASP.NET application at {VirtualPath} has an
    empty name.`, or `The request value "{name}" for the classic ASP.NET application at {VirtualPath} is null: give it a
    function, which may return null for a request without the value.`
16. **`ArgumentException`**, for `options`: `An application value for the classic ASP.NET application at {VirtualPath}
    has an empty name.`, or `The application value "{name}" for the classic ASP.NET application at {VirtualPath} can't
    be given: ASP.NET or the .NET Framework keeps an AppDomain's own data or settings under that name.`, or `The
    application value "{name}" for the classic ASP.NET application at {VirtualPath} can't be given: names that begin
    with "." are kept for ASP.NET's own.`, or `The application value "{name}" for the classic ASP.NET application at
    {VirtualPath} can't cross into ASP.NET's AppDomain: BinaryFormatter can't serialize its {type}.`, with
    BinaryFormatter's exception inside, or, on .NET 10 without BinaryFormatter, `The application value "{name}" for the
    classic ASP.NET application at {VirtualPath} is a {type}, which crosses into ASP.NET's AppDomain only through
    BinaryFormatter. …`: see [values from the host](values.md#when-a-value-cant-cross).
17. **Whatever .NET throws** for a `PhysicalPath` that is not a valid path.
18. **`DirectoryNotFoundException`**: `The application's folder {PhysicalPath} does not exist.`, where `{PhysicalPath}`
    is the folder's full path, ending in a backslash. A relative path is resolved against the process's current
    directory: see [`PhysicalPath`](#physicalpath).
19. **`ArgumentOutOfRangeException`**, for `options`: `Not a way for an application to recycle.`
20. **`ArgumentException`**, for `WarmUpUrls`, under `Overlapped` only: `The classic ASP.NET application at
    {VirtualPath} can't warm up with a URL that names a user: its requests carry no credentials.`, or `The classic
    ASP.NET application at {VirtualPath} can't warm up with {url}: that is neither a path, which starts with '/', nor
    an http or https URL of the application's, or is below one of its HiddenSegments.`
21. **`InvalidOperationException`**, for an application with `ThreadPool` when the server is Kestrel and runs a
    request's code on the thread that read it. On .NET Framework, with `ApplicationSchedulingMode.Inline`: `The ASP.NET
    application for {VirtualPath} can't have its Threads at ThreadPool, as Kestrel's ApplicationSchedulingMode is
    Inline: its pages would run on Kestrel's I/O threads, and one that waits for its client to take what it writes would
    wait for the thread it holds. Leave ApplicationSchedulingMode at Default, or the application's Threads at
    Dedicated.` Kestrel fixes its `ApplicationSchedulingMode` as the host builds it. On .NET 10, with
    `UnsafePreferInlineScheduling` in the options of `UseSockets`: `The ASP.NET application for {VirtualPath} can't have
    its Threads at ThreadPool, as Kestrel's sockets have UnsafePreferInlineScheduling on: its pages would run on the
    threads that read their requests, and one that waits for more of its request's body would wait for the thread it
    holds. Leave UnsafePreferInlineScheduling off, or the application's Threads at Dedicated.` A server of another kind,
    or one that wraps Kestrel, isn't checked.
22. **`FileNotFoundException`**, at the first mapping of the process: `Alethic.AspNetCore.SystemWeb.Shim.dll is not in
    a systemweb folder beside the application; looked in {folders}. Building or publishing an application that
    references the Alethic.AspNetCore.SystemWeb package puts it there; an application deployed by hand needs its
    systemweb folder too.`
23. **`InvalidOperationException`**, at the same: `{file} is version {actual}, but this Alethic.AspNetCore.SystemWeb.dll
    is version {expected}. Both come from the same package; redeploy the application's systemweb folder.`
24. **`InvalidOperationException`**, on .NET 10: `This process runs with CET hardware shadow stacks, which the .NET
    Framework runtime that Alethic.AspNetCore.SystemWeb loads is not compatible with. Set <CetCompat>false</CetCompat>
    in the application's project file. The Alethic.AspNetCore.SystemWeb package does this by default; something has
    set it back.`
25. **`InvalidOperationException`**, on .NET 10: `{what} failed: 0x{hr}`, where `{what}` names the call that failed to
    load or start the .NET Framework runtime. The machine needs .NET Framework 4.8: see
    [getting started](getting-started.md#what-you-need).
26. **`InvalidOperationException`**: `Starting the System.Web bridge failed: 0x{hr}.` The .NET Framework side could not
    start. Its error, `Bootstrap failed.`, with the reason as the entry's exception, is in the log, or on standard error.
27. **`InvalidOperationException`**, with `StartImmediately`: `Creating the ASP.NET AppDomain for {VirtualPath} at
    {PhysicalPath} failed: 0x{hr}. The log has the details.` The log has the reason: an application value that the
    AppDomain couldn't deserialize, say.
28. **`NotSupportedException`**, with `StartImmediately`: `The ASP.NET application for {VirtualPath} at {PhysicalPath}
    is in partial trust, which isn't supported: its AppDomain refuses the library. Its trust level must be Full.` See
    [web.config settings](web-config.md#trust).
29. **`InvalidOperationException`**, with `StartImmediately`: `The new ASP.NET AppDomain for {VirtualPath} at
    {PhysicalPath} began to unload as it was created {Count} times in a row. Does the application's start-up change its
    bin, App_Code, App_Browsers or web.config, or unload its AppDomain?` Or a deployment was still changing them.
30. **`InvalidOperationException`**, with `StartImmediately`: `ASP.NET could not initialize the application for
    {VirtualPath} at {PhysicalPath}. The log has the details.` The log has ASP.NET's own error: code in `App_Code` that
    doesn't compile, say, or a `web.config` that doesn't parse.

[Troubleshooting](troubleshooting.md#the-host-doesnt-start) says what to do about each. What fails after the host has
started is never thrown to the host: clients get 503 or 500, and the log says why. See
[troubleshooting](troubleshooting.md#requests-get-503). The one exception is the host's own code: what a function of
[`RequestValues`](#requestvalues) throws comes out of the mapping's middleware, and so does `InvalidOperationException`
for a value it gives that can't cross, as for any middleware that throws.

## What there is no API for

- **A running application.** The host can't inspect an application, recycle it, or ask whether it is up, and no public
  type stands for one. [Recycling](recycling.md#recycling-on-demand) says how to recycle one all the same.
- **Endpoint routing.** The mappings are middleware, with no overload for endpoints, so endpoint conventions don't
  apply to them. See [mapping](mapping.md#beside-aspnet-core-endpoints-and-middleware).
- **Binding to configuration.** No method reads the options from `IConfiguration`. Read values in `configure` instead:

  ```csharp
  // .NET 10
  app.MapSystemWeb("/", Path.Combine(AppContext.BaseDirectory, "site"), options =>
      options.MaxConcurrentThreads = app.Configuration.GetValue(
          "SystemWeb:MaxConcurrentThreads", options.MaxConcurrentThreads));
  ```

  This takes the place of the `MapSystemWeb` line of [getting started's](getting-started.md#a-net-10-host) host, and
  needs `using Microsoft.Extensions.Configuration;` for `GetValue`. Without the setting, the default stays.

  On .NET Framework, a `WebHostBuilder` has the configuration as a service:

  ```csharp
  // .NET Framework 4.8
  .ConfigureAppConfiguration(configuration => configuration.AddEnvironmentVariables())
  .ConfigureServices(services => services.AddSystemWeb())
  .Configure(app =>
  {
      var configuration = app.ApplicationServices.GetRequiredService<IConfiguration>();
      app.MapSystemWeb("/", site, options =>
          options.MaxConcurrentThreads = configuration.GetValue(
              "SystemWeb:MaxConcurrentThreads", options.MaxConcurrentThreads));
  })
  ```

  These lines take the place of the `ConfigureServices` and `Configure` lines of
  [getting started's](getting-started.md#a-net-framework-48-host) host, which then needs
  `using Microsoft.Extensions.Configuration;` too. They read the setting from the environment variable
  `SystemWeb__MaxConcurrentThreads`.

  Read single values this way. Binding a section to the options, with `Bind`, adds to the lists rather than replacing
  them: a `DefaultDocuments` entry in configuration comes after the four defaults.

## Fixed values

These are built in. No option changes them.

- **5 seconds**: how long requests get 503 after a failed attempt to create an AppDomain, before the next request makes
  another.
- **1 second**: how long requests get 503 when there is no AppDomain to call yet, though nothing has failed, before
  the next request looks again.
- **10 seconds**: how long a new AppDomain waits for the last one to leave ASP.NET's table under the same app ID. After
  that, requests get 503 until it has, and a mapping with `StartImmediately` goes on without one.
- **3**: how many new AppDomains in a row may begin to unload as they are created, before requests get 503 for 5
  seconds, or a mapping with `StartImmediately` fails.
- **1 second**, under `Overlapped`: how long the host waits, once ASP.NET has decided to recycle, before it creates the
  new AppDomain; and again when a change makes the new one unload as it is created.
- **5 seconds**, under `Overlapped`: from a failed attempt to the next, twice as long after each failure, up to
  **60 seconds**.
- **1 minute**, under `Overlapped`: how long an AppDomain must serve to have settled. When three in a row are to unload
  sooner, the next attempts come as after failures.
- **60 seconds**, under `Overlapped`: how long a new AppDomain may wait for its turn, be created or warm up before the
  log says so.
- **5 minutes**, under `Overlapped`: how long creating a new AppDomain may take before the last one unloads all the
  same.
- **Once a minute**: at most, the Warnings that requests wait for a thread, or get 503 as the wait queue is full.
- **1 second**: how often the host looks whether .NET 10's thread pool runs what is queued to it, once an application
  with `ThreadPool` has been mapped, and how long that may wait before the log says so, at most once a minute.
- **2 seconds**: how long what an ASP.NET AppDomain queues to .NET Framework's thread pool may wait before the log says
  so, and on a .NET Framework host what the host queues to it too: once while it lasts, at most once a minute for each.
  The .NET Framework side looks twice a second.
- **20 seconds**: how long a dedicated thread with nothing to run waits before it ends.
- **512 KB**: the stack of each dedicated thread. With `ThreadPool`, requests run on the host's thread pool, whose
  threads have the host's default stack: see [threads](threads.md#memory).
- **2 minutes**: how long the library reads on in a body the application left unread, once the response is complete;
  **5 seconds** once the host is stopping.
- **1 GB**: the most of a body read before ASP.NET gets the request, whatever `UploadReadAheadSize` says.
- **256 KB**: how much of a response may be on its way before a flush waits, until half of it is left.
- **`Mozilla/5.0 (compatible; Alethic.AspNetCore.SystemWeb-WarmUp)`**: the User-Agent of warm-up requests.
