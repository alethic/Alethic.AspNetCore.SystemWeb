# Architecture

This library serves a classic ASP.NET (System.Web) application from Kestrel, in the same process. System.Web runs only on
.NET Framework, so that is where ASP.NET always runs; what differs between the targets is who else is in the process.

```
 host                                                .NET Framework 4.8 runtime
 (.NET 10, or the same .NET Framework runtime)       ───────────────────────────────────────────
 ──────────────────────────────────────────          default AppDomain: NativeEntry
 Kestrel ─► SystemWebMiddleware                        CreateHost, StopHost
             │ write request into one buffer         ASP.NET AppDomain (one per application, two during an overlapped recycle)
             │ ProcessRequest(ptr, len, id) ───────►   NativeHost.ProcessRequest
             │                                           └► HttpRuntime.ProcessRequest(SystemWebWorkerRequest)
             │   ReadBody(id, buffer, event) ◄─────────── the rest of a large body, as the application reads it
             │   Flush(id, part) ◄─────────────────────── one call per flush; the final flush comes with the end
             │   copy → queue
             └ queue → response (async)
```

## The two assemblies

- **`Alethic.AspNetCore.SystemWeb`** (net48 and net10.0) is the host side: `AddSystemWeb`,
  `AddSystemWebApplication`, `MapSystemWeb`, `MapSystemWebApplication`, the middleware, and the bridge.
  It depends on Kestrel 2.3 on .NET Framework and on the ASP.NET Core shared framework on .NET 10.
- **`Alethic.AspNetCore.SystemWeb.Shim`** (net48 only) runs inside the .NET Framework runtime: `NativeEntry` in the
  default AppDomain, and `NativeHost` and `SystemWebWorkerRequest` in each ASP.NET AppDomain. It is never referenced.
  The package carries it in a `systemweb` folder, and its `Alethic.AspNetCore.SystemWeb.targets`, in `buildTransitive`
  under a folder for each target framework, makes its files `None` items of the application, with
  `CopyToOutputDirectory` and `CopyToPublishDirectory`, so the ordinary build and publish put them in a `systemweb`
  folder beside the application. They go as the library beside them goes, so
  the two stay one build: the build copies them whenever they differ (`IfDifferent`, or `Always` before MSBuild 17.14),
  and publishing only when they are newer, as it does the library, except in a single-file publish, which bundles the
  library afresh each time. `ExcludeFromSingleFile` keeps them beside the executable in a .NET single-file publish. The
  default AppDomain loads it from there; the host side looks beside the executable too, since an application that
  extracts itself (`IncludeAllContentForSelfExtract`) runs from another folder. At startup the host side checks it is
  the same version as itself. Each ASP.NET AppDomain loads the same file, by path (see Starting), so the library writes
  nothing to the application's folder, `bin` included. It depends on nothing but the framework: an ASP.NET AppDomain
  looks for a dependency by name in the application's `bin`, among the application's own versions, and would find the
  wrong one or none. Earlier versions copied it into `bin`, and a copy may still be there. Each AppDomain runs the one
  in `systemweb` all the same, but a lookup by name finds the copy, before anyone is asked. So what System.Web keeps by
  its name, the type of a module, goes by an alias only the running build answers to (`OwnAssembly`).
- **Both are strong-named**, like every assembly in the repository, with the checked-in `Alethic.AspNetCore.SystemWeb.snk`. Each
  AppDomain that loads `Alethic.AspNetCore.SystemWeb.Shim`, the default one and each ASP.NET one, answers a lookup by name for it
  with an `AssemblyResolve` handler, only for the same name, version and public key token, or for its alias, so two
  versions of the library in one process each keep their own.

## Starting

`MapSystemWeb` refuses what it can before anything starts, as the .NET Framework runtime, once started, stays for the
life of the process: a folder not given or not there, a warm-up URL that isn't the application's or that it hides, an
application on the thread pool in a 32-bit .NET 10 host or under Kestrel's inline scheduling, 2.3's `Inline` or
.NET 10's `UnsafePreferInlineScheduling` for its sockets, a `MinPoolThreads` for an application on dedicated threads
(see On the thread pool), and a mapping that no request could reach. ASP.NET Core tries mappings in order, and each
takes every request under its path, so a mapping under one made before it on the same pipeline, or on a branch made
after `/` was mapped, would never get one. The paths are kept among the pipeline's properties, which a branch reads as
its parent's until it sets its own, marked with the pipeline they belong to. A branch's paths may lie below its
parent's, as under `Map`, so of its parent's only `/` counts, and branches by host name, say, can each map `/`. Under
`MapWhen` and `UseWhen` a branch's paths are its parent's, but a branch can't tell which it is under: one that maps a
path its parent mapped before it goes unnoticed, as does a `Map` branch under such a path, though the parent's mapping
takes all their requests.

What `AddSystemWebApplication` registers is the application itself: a `SystemWebApplication`, as a keyed singleton
under its name, whose factory makes it from a description of the application, a `SystemWebRegistration`, and starts it
through `SystemWebRuntime`. The first `MapSystemWebApplication` with its name asks the host's services for it, which
starts it, and the next ones get the same one: one `SystemWebApplication`, with one app ID and one AppDomain at a time,
however many mappings there are. ASP.NET Core's service provider makes a singleton once, even when two ask for it at the
same moment, and an application that nothing maps never starts. Two applications under one name are refused, as the provider
would otherwise take the last without a word; the check looks only at keyed `SystemWebApplication` services, so the
host's own keyed services may have the same names. `MapSystemWeb` makes such a description too, with no name, and an
application for each.

`HostBridge.EnsureStarted` runs once per process. It allocates the bridge table (`Interop/NativeBridgeTable.cs`) in
native memory and puts the host's callbacks in it. Then it calls `NativeEntry.Bootstrap` with the table's address:

- **On .NET 10**, through the .NET Framework's hosting API: `CLRCreateInstance`, then `ICLRMetaHost::GetRuntime`,
  `ICLRRuntimeInfo::GetInterface(ICLRRuntimeHost)`, `ICLRRuntimeHost::Start` and `ExecuteInDefaultAppDomain`, all
  through their COM vtables directly.
- **On .NET Framework**, by loading the assembly into the host's own default AppDomain and calling it.

`Bootstrap` puts its entry points in the table: `CreateHost` and `StopHost`. `CreateHost` is told which way to host the
application, a `HostingMode`, and runs that way's pipeline (below). The pipeline creates an ASP.NET AppDomain with
`ApplicationManager.CreateObject`, under the application's app ID (below). `CreateObject` creates an AppDomain only
around an object of a type the new AppDomain looks up by name, and an ASP.NET AppDomain looks only in the GAC, the
application's `bin` and its codegen folder. So the AppDomain is created around a `System.Web.Hosting.ISAPIRuntime`, the
object IIS's classic mode creates in every ASP.NET AppDomain, and the library's `NativeHost` is then created in it with
`AppDomain.CreateInstanceFromAndUnwrap`, from the file the default AppDomain loaded. A static constructor first gives
the AppDomain an `AssemblyResolve` handler for the library. Remoting's calls on the `NativeHost` find their methods
through the object itself and need none, but anything else that looks the library up by name, the application's own
reflection say, finds it there.

Then the application's values, if it has any, become the AppDomain's data. `CreateHost` is given them as a block in the
encoding of a request's values (see A request), which the host wrote once, at the mapping, and keeps for the length of
the call. The `PublishValues` step, after `EnterAppDomain`, has the `NativeHost` read the block in the new AppDomain,
where what came through BinaryFormatter is deserialized and its types load from the application's `bin`, and set each
value with `AppDomain.SetData`: all of them, or, if one fails, none, and the creation fails. ASP.NET has run the
application's start-up code by then, its `PreApplicationStartMethod`s and App_Code's `AppInitialize`, which see none of
them; `Application_Start` runs with the first request, and sees them all. A name that the start-up code has set is
refused rather than overwritten, as a name of ASP.NET's or the .NET Framework's own is at the mapping
(`ApplicationValueNames`). An application that ASP.NET could not initialize gets none of its values, and the creation
goes on, as it does if one can't be deserialized while the application is offline (see Recycling).

The `NativeHost` then publishes `ProcessRequest`, `WarmUp` and `Release`. Those are function pointers made from
delegates created *in that AppDomain*, and in .NET Framework such a pointer belongs to its delegate's AppDomain, so
calling it lands straight inside ASP.NET's AppDomain. The `NativeHost` takes no remoting lease, so remoting holds it,
and those delegates with it, until the AppDomain unloads. The default AppDomain keeps its proxy, by the host's token,
for `StopHost`, which starts the AppDomain's shutdown from inside: by then its app ID may name its replacement too.

Only once the `NativeHost` has the host's callbacks does it register with ASP.NET. ASP.NET stops every registered
object as it unloads an AppDomain, once it has begun to take the AppDomain out of ApplicationManager's table, and a
`Stop` that called the host through a callback not yet set would end the process. If ASP.NET started to unload the
AppDomain while it was being created, a deployment's change to `bin` say, its pass over the registered objects may have
come too early to find the `NativeHost`, and would then wait out its `shutdownTimeout`, or have found nothing and gone
on. So once registered, the `NativeHost` reads HostingEnvironment's own record of whether it has begun to take the
AppDomain out of the table, its private `_removedFromAppManager`, under the lock that registering takes too, and stops
at once if it has. If it has not, the pass is yet to come and will find the `NativeHost`, however long ASP.NET first
waits out file changes (see Recycling). `CreateHost` also stops the `NativeHost` if the table no longer has the
AppDomain, for the case the record cannot be read. An AppDomain that has begun to leave before the `NativeHost`
attaches is let go, and `CreateHost` tells the host so: if it has unloaded before `CreateObject` could return, which
then throws `AppDomainUnloadedException`; if it is out of the table by the time `CreateObject` returns, before the
library is even loaded into it; or else if the record says so.

The table cannot tell in one case. ApplicationManager holds its lock for the app ID while `HostingEnvironment.Initialize`
runs the application's start-up code, its `PreApplicationStartMethod`s and App_Code's `AppInitialize`, and records the
AppDomain only after that. Start-up code that shuts the AppDomain down on the same thread, with
`HttpRuntime.UnloadAppDomain()` say, has ASP.NET take it out of the table before it is there; `CreateObject` then puts it
there, and nothing takes it out again until it unloads. HostingEnvironment's record says it is going, and it is let go;
the next attempt waits for it to unload (see Recycling). ASP.NET unloads it a third of a second or so later, from .NET
Framework's thread pool, and if `CreateObject` has not returned by then, it throws `AppDomainUnloadedException`.
Start-up code that goes on after asking can hold it up that long, as can compiling App_Code and Global.asax, which
`Initialize` does after the `PreApplicationStartMethod`s, or a busy machine. The table then has the AppDomain only as
one unloaded, if at all, which the next `CreateObject` replaces; it is let go all the same, and the next attempt
needn't wait. If it unloaded before `Initialize` returned, ASP.NET also reports it in the Windows Application event
log, as an AppDomain that failed to initialize.

The `ISAPIRuntime` has then done its part. Its `Stop` calls `AppDomainRestart` in `webengine4.dll`, which belongs to
IIS, so it is unregistered before ASP.NET would stop it: once the `NativeHost` is registered, as ASP.NET unloads an
AppDomain when its last registered object goes.

Every AppDomain of an application runs under the one app ID, as under IIS, where it is the application's metabase path,
`/LM/W3SVC/1/ROOT/legacy`, through every recycle and every restart of the worker process. ASP.NET keeps an
application's compiled output in Temporary ASP.NET Files, in a folder named by a hash of the app ID and the physical
path, so it reuses what it compiled; an ID per AppDomain would leave a folder behind on every recycle and compile
everything again.
The host side makes the ID from the application's folder and virtual path, ignoring case: `SystemWeb/`, a hash of the
folder, then the virtual path, as in `SystemWeb/3f2a9c1e/legacy`. Not `/LM/`: WCF reads that as hosted in IIS. Two
applications on the same folder and path at once would share AppDomains under one ID, so the later gets a number
after the hash, `SystemWeb/3f2a9c1e-2/legacy`. An application gives its ID back when it stops, and one started on the
same folder and path afterwards gets it again.

### The ways to host

What the ways to host an application have in common is large, and what sets them apart is what ends the AppDomain, and
when. So each is a list of steps, some its own and some shared, in a class deriving from `Hosting/ApplicationHosting.cs`
on the .NET Framework side, which runs them. All three are in one class, `ExternalHosting`, which is given the step
that sets each apart:

| `HostingMode` | Steps |
| --- | --- |
| `External` | `RequireFreeAppId`, `OneAtATime`, `RequireFreeAppId`, `KeepLimitsOfThreads`, `CreateAppDomain`, `EnterAppDomain`, `PublishValues`, `HeedFileChanges`, `Attach` |
| `ExternalUnwatched` | the same, with `IgnoreFileChanges` for `HeedFileChanges` |
| `ExternalOverlapped` | the same, with `AskBeforeUnloading` for `HeedFileChanges` |

As with ASP.NET Core's middleware, each step is around the ones after it, which it runs by calling `next`. So
`OneAtATime` holds its lock until the rest is done, `CreateAppDomain` unloads its AppDomain if anything after it fails,
and `RequireFreeAppId` ends the run by not calling `next`. The steps share a `HostingContext`, and whatever the way,
what comes out is a `NativeHost` in the application's AppDomain, attached to the host: everything from there on,
requests and stopping alike, is the same code for all.

The host side is split the same way. `SystemWebApplication` starts an application, finds each request its AppDomain,
holds off after a failure, and stops it; `ExternalApplication`, which derives from it, says where an AppDomain comes
from and what follows when it goes; and `OverlappedApplication`, which derives from that, has the next AppDomain take
over before the last goes.

## A request

- **Handing over.** The middleware reads the first part of the body, as IIS does: 48 KB, unless `UploadReadAheadSize`
  says otherwise, or all of a shorter one. It writes the request with that part into one pooled buffer (the format is in
  `RequestWriter`), and calls `ProcessRequest` with a pointer to the buffer and an ID, a GC handle to the request's
  state. With it go what only the host knows of who is at the other end, described [below](#who-is-asking): the client's
  certificate, a handle to the access token of the Windows account that has signed in, and a few server variables. A
  body that came without a length, chunked over HTTP/1.1 or with no `Content-Length` over HTTP/2 or HTTP/3, which have
  no chunked coding, goes to ASP.NET with a `Content-Length`, in place of any `Transfer-Encoding`, if that part is all
  of it. So does one with the length of another: ASP.NET Core's request decompression leaves the compressed body's.
  ASP.NET reads no further than a `Content-Length` says, so the host goes by the end of the body itself, and passes on
  no length that has proved wrong.
- **Values from the host.** Before it starts on the body, so that one that throws leaves nothing to undo, the
  middleware runs the application's `RequestValues` functions, and the request carries what they give, after the
  certificate: the simple kinds in an encoding of the library's own, whose kinds `NativeValueKind` numbers on both
  sides, and anything else as a BinaryFormatter stream, which .NET 10 writes only where the host has turned
  BinaryFormatter back on. A `DateTime` goes as its ticks and kind, but a local time on the first pass through the hour
  that a fall back repeats goes as its UTC instant, which the other side turns back with `ToLocalTime`: a bit of
  `DateTime`'s own, which neither ticks nor kind show, tells it from the same clock time on the second pass, and only
  that conversion sets it. The .NET Framework side deserializes the streams as it makes the worker request, so that a
  type the AppDomain can't load fails the request before any of the application's code runs. BinaryFormatter by itself
  doesn't fail for every such type. For a value inside a `Hashtable` or a `Dictionary<string, object>`, it puts an
  object of its own in the value's place and goes on. For a nested type that can't load, for want of its base class say,
  it makes an object of the class around it. So it is given a binder, `ValueBinder`, which finds each type first, and
  throws if there is none, or if it has the class around it, which the names tell. It has BinaryFormatter do the
  finding, by reading an empty array of the type. If the library asked .NET Framework for the type itself, it could get
  another one. What .NET Framework finds depends on which assembly asks, and the library's is loaded by its path. Such
  an assembly gets a copy that the application has loaded by path, a plug-in's say, before the one in `bin`. The
  application's pages use the one in `bin`, and can't cast an object of the other. BinaryFormatter doesn't say why it
  fails, so `ValueBinder` asks .NET Framework then. If the type loads by that time, it takes it: BinaryFormatter
  remembers the class around a nested type that couldn't load, even once the application can find the library that was
  missing. It also reads the name of .NET 10's core library, which .NET 10 writes for the `TimeSpan` of a
  `List<TimeSpan>`, as that of .NET Framework's. A request to an application that ASP.NET could not initialize loses its
  values here, as does one with a value that can't be deserialized while the application is offline (see Recycling). The
  others go in `Items` in `SetEndOfSendNotification`. ASP.NET calls that with the request's new `HttpContext` before
  anything of the application's, the first `Application_Start` and the modules' `Init` included, and outside any `try`,
  so it does nothing there that can throw.
- **Inside ASP.NET.** The .NET Framework side copies the request out and has ASP.NET process it, as a
  `SystemWebWorkerRequest`, on the thread the host calls on: a dedicated thread, or a thread of the host's thread pool
  if the application's `Threads` says `ThreadPool` (see Threads). The worker request buffers the response and calls the
  host's `Flush` once per flush, and once more for each large file in it, with pointers into pinned arrays. The final
  flush is held back and sent with the end of the request, so a buffered response costs one call back.
- **Back in the host.** The host copies each flush into pooled buffers and queues it. The middleware writes the queue to
  the response asynchronously.
- **The rest of the body.** ASP.NET asks for it with `ReadBody`, as the application reads. The host reads a block of it
  from the server, 64 KB at most, only once ASP.NET has taken the last one, so a client sends no faster than the
  application reads. If the rest can't be read, as the client has gone, say, or has sent something malformed or too
  much, the worker request throws, as ASP.NET would take an end for the end of the body.
- **Large files.** What ASP.NET sends of a file, if it is over 64 KB, crosses as a handle, which ASP.NET's side has
  opened, as whoever the request impersonates, and the host duplicates. The host reads the file as it writes it. The
  handle is a synchronous one: .NET Framework binds an asynchronous one to its own completion port as it opens it, and
  no other runtime could use it.

No call into the host waits for the client. Where there is nothing to read yet, or over 256 KB still to be written, the
host says so, and ASP.NET's side waits for an event, which the host sets once there is something to read, or no more
than half of that left to write. ASP.NET aborts the thread of a request that has run out of `executionTimeout`, wherever
it is. On .NET Framework that would be in the host's own code, as the two share a runtime, and could leave its queue or
its pooled buffers in pieces; so a thread waits where it may be aborted, and every call into the host is made in a
`finally`, which no abort interrupts. And what asks asynchronously, with `BeginRead` or `BeginFlush`, then holds no
thread while it waits.

Nor does such a call touch the request's `HttpContext`, which is for one thread at a time, and belongs to the one that
writes the response. Two that look something up in it at once can each clear what the other has just found: under load
on .NET Framework, one response in some hundred thousand failed on a `RequestAborted` that was null for a moment. So
`RequestState` and `RequestBody` take what ASP.NET's threads need, the server's body, the tokens that say the client has
gone and the means to abort the connection, before ASP.NET gets the request. Those tokens are two, `RequestAborted` and
the connection's own: Kestrel no longer cancels the first once it has the last of a response whose length it knows, and
an application may go on after that, and ask.

A flush that has handed over a large file also waits until all of it has been read, as the application may change or
delete the file once the flush has returned. Until it has been read nobody can write to the file, as it is to go out
with the length it had; but it may be deleted, or replaced by another. A flush that finds the client gone throws the
`HttpException` IIS's does (`0x800704CD`), by which an application that sends for as long as there is someone to send to
knows when to stop. Kestrel takes without a word what is written once the client has gone, and cancels its tokens only
later, on the thread pool, in turn with all else that waits there. So the host asks after each piece, before ASP.NET is
given room again, which would otherwise go on as if all had gone out. A flush of Kestrel 10's writer says so at once,
where middleware has left that writer in place. Middleware that compresses or caches the response has a body of its own
there, whose flush would send what it holds back. Nor may the host flush Kestrel's writer behind it: the middleware may
be collecting what it sends in that writer's memory, which a flush takes away. So with each flush, and whenever ASP.NET
asks whether the client is connected, the host also looks at the connection's socket (`IConnectionSocketFeature`), which
Kestrel 10's sockets transport disposes of before it lets a write that waits for room go on, or drops one. Behind such
middleware that leaves only the tokens to tell of a request that the client gives up over HTTP/2 while it keeps the
connection, and of any over a transport without sockets, as HTTP/3's. HTTP.sys never has more than `RequestAborted` to
tell.

Kestrel 2.3's flush says nothing, but private fields of its own do, which the host reads after each piece, with each
flush, and whenever ASP.NET asks whether the client is connected. Its sockets transport sets `_aborted` as it shuts
the connection, before it lets a write that waits for room go on, or drops one; the host finds that connection as the
transport has it, `IConnectionTransportFeature`, not through its lifetime, which middleware may replace. Its HTTP layer
sets `_ioCompleted` before it drops what is written of its own accord, as it does once the client has closed its side.
Over another transport only `_ioCompleted` and the tokens tell; with another server, or a version of Kestrel without
those fields, only the tokens. Where Kestrel 2.3 serves without one of the two, the host logs that the first time.

The last flush of a request never waits: what is left is the host's, and a slow client holds no thread for it.

None of this may fail the flush that brings a client the last of a response with a `Content-Length`: the client may well
leave once it has that, and the application's code after the flush would never run. So the host looks whether the client
is there before it queues the first part of a flush, not after, when the part may have gone out already. With each later
part, and once a flush that waited has room (`FinishFlush`), the question is instead whether the response was cut short.
A client that goes cuts it short only until the host writes the last piece, which the host notes just before, if the
client hasn't gone already. From then on it doesn't ask after the piece either, and a client that goes fails only the
next flush. The tokens don't tell the two apart: the connection's is cancelled whenever the client goes, and with
HTTP.sys so is `RequestAborted`.

What ASP.NET sends once it has heard that the client has gone is none of the response: its error page, say, as a flush
has failed. The client doesn't get that. But middleware that keeps the response would take it for the end, and a cache
would then serve half a page as a whole one. Nor can the host go by the tokens there: they may say so only later, or
never, where middleware has put a token of its own in `RequestAborted` to go on without its client. So the host marks
what ASP.NET sends from then on (`ResponseChunk.ForNobody`), and writes none of it. Unless the response was whole by
then, by its `Content-Length`, it was cut short. What follows ASP.NET's own `Response.Close()` isn't marked, though
ASP.NET takes the client for gone from then on as well: after a flush the response ends in order, and with nothing
flushed the connection drops.

A page that catches the failure and writes on is cut short too, as the host can't tell the rest of it from ASP.NET's
error page. For one that has seen `Response.IsClientConnected` false, ASP.NET itself sends nothing more, not even the
response's end, which the .NET Framework side reports as a response that isn't whole.

The middleware in front hears that a response was cut short from the exception that comes out of the mapping: on .NET
Framework, only if part of the response had come, and no `Content-Length` shows what is missing. ASP.NET Core's
exception handlers tell a client that has gone from an error of the application's by `RequestAborted`, which Kestrel may
not have cancelled yet. So on .NET 10 the host puts a cancelled token there first.

Over HTTP/2 the requests of a connection share a window, which is how much the client may send before anybody has read
it: 1 MB by default with Kestrel, of which each request may take 768 KB. ASP.NET runs the requests of a session one at a
time, and nobody reads the bodies of those that wait for it. Two of those fill the window, and the request that runs
then never gets the rest of its own. So `AddSystemWeb` widens it to what all of a connection's requests may send
(`Http2ConnectionWindow`), and twice that, as Kestrel gives back what has been read only once that is half of it. The
requests' own windows still limit what a client can have unread, to 75 MB by default. HTTP/3 needs nothing, as Kestrel
there takes what each request sends into a buffer of its own.

The library supplies what IIS would otherwise:

- `Content-Length`, which ASP.NET reports through `SendCalculatedContentLength`, a method the base class ignores.
- A canonical path, as HTTP.sys makes one, described after this list.
- Default documents.
- A redirect from a folder's URL to its canonical URL with a trailing slash, the application's own URL included.
- Hiding `bin` and the other special folders, which the classic pipeline would otherwise serve. The segments of the
  canonical path are compared as Windows reads them, so `bin.` and `bin::$INDEX_ALLOCATION` are hidden too.
- The split of path info, which IIS makes at its handler mappings: at the first dotted segment that is an existing
  file, or is no folder and matches a handler's path in `<httpHandlers>`, whether or not a file is there. The handlers
  are those that apply at that segment, ASP.NET's own `*.svc` and `*_AppService.axd` among them, so ELMAH's
  `/elmah.axd/stylesheet` reaches ELMAH with the path info `/stylesheet`.
- An IPv4 client's address, and the server's own, in IPv4 form, as IIS reports them. For `*`, `+` or a host name other
  than `localhost`, Kestrel listens on a dual-mode socket, which sees an IPv4 client as `::ffff:10.0.0.5`; ASP.NET gets
  `10.0.0.5`.

HTTP.sys makes a URL's path canonical before IIS sees it: a backslash and an escaped slash are slashes, empty segments
go, and dot segments are resolved. Kestrel decodes `%5C` to a backslash, leaves `%2F` as it is, and resolves dot
segments only between slashes. So the middleware does the rest, and serves the request at the canonical path, in place.
ASP.NET gets that path in `Path`, `FilePath`, `PathInfo` and the server variables made from them (`PATH_INFO`,
`SCRIPT_NAME`, `URL`).

`RawUrl` is the canonical URL too, as under IIS. A page's relative redirects start from it, and a page may redirect to
it: as sent, `//example.com/..%5CPage.aspx` would take the client to another host. The links and the form ASP.NET writes
into a page start from it as well, though the browser resolves them from the URL it sent, so a form at a `%5C` URL may
post to another page, as it does under IIS. `RawUrl` is made from the URL as sent, in the same steps as the path. So the
two name the same page, and an application may check either, unless middleware has rewritten the request's path, which
doesn't change `RawUrl`. What else the path has escaped stays so there, where IIS gives it decoded.

Not every path is served so:

- A path that would climb above the application gets 400. So does a URL that climbs above the root, which HTTP.sys
  refuses with 403 and Kestrel would serve without its `..`, and one with more than 256 slashes, which HTTP.sys refuses
  with 400: ASP.NET looks for the configuration of every folder on a path, and takes minutes over a few thousand.
- A path with an escaped percent sign, or one that begins no escape, goes to ASP.NET with any `%2F` left in it, as
  Kestrel makes `%2F` of `%252F` and `%%32F` too, which are no slash. ASP.NET refuses a percent sign in a path, unless
  `requestPathInvalidCharacters` lets one through.
- What Kestrel has resolved stays so, in `RawUrl` too. It has a `..` take whatever stands between the two slashes before
  it, so `/a//../b` comes as `/a/b` and `/a%5Cx/../b` as `/b`, where HTTP.sys makes them `/b` and `/a/b`. Of a whole
  URL, which a client may send as it does to a proxy, it takes the path that .NET's `Uri` finds: that has lost a `..` at
  the root, which isn't refused then, and `RawUrl` has it escaped anew.

The middleware makes the path canonical in its own branch of the pipeline, on the path below the branch's `PathBase`,
and rewrites no path for the rest of the application. HTTP.sys does it before IIS picks an application or applies a
rule, but ASP.NET Core has routed the request by then, `Map` and any middleware before `MapSystemWeb` alike, on the path
as Kestrel decoded it. So `Map("/legacy")` takes neither `/legacy%5CDefault.aspx` nor `//legacy/Default.aspx`, and with
`/` mapped too, the root application serves both as its own `/legacy/Default.aspx`, where IIS serves both from the
application at `/legacy`. Middleware that runs before `MapSystemWeb` sees the path as Kestrel decoded it, not in
canonical form, so a check on paths there must allow for that; rules in the application's `web.config` apply to the
canonical path.

Default documents and the folder redirect look only inside the application's folder. A path that names nothing there,
one with a `:` say, goes to ASP.NET as it is, and ASP.NET answers it.

On an early `Response.Flush()` over HTTP/1.1, ASP.NET adds `Transfer-Encoding: chunked` and frames the chunks itself.
Kestrel passes app-framed chunks through untouched. ASP.NET adds the header whatever the method, though, and Kestrel
refuses it on a response that cannot have a body: one to `HEAD`, or a 1xx, 204, 205 or 304. Such a response goes out
without ASP.NET's `Transfer-Encoding` and without its body, which for `HEAD` is only that framing. `HEAD` and 304 keep
ASP.NET's `Content-Length`, the length a GET would have; a 205 says 0, and 1xx and 204 have none.

Over HTTP/2 and HTTP/3, which Kestrel speaks on .NET 10 only, ASP.NET adds no `Transfer-Encoding` and frames nothing, as
it checks for HTTP/1.1, so a flushed response goes out in the protocol's own frames.

`Response.Close()` takes effect after the flushes before it, which may still be on their way to the client: the host
queues the close behind them, and tells ASP.NET from then on that the client has gone. If nothing has gone out, the
connection is aborted, as IIS resets it, and middleware before the library's sees a status of 499, as a cache would keep
a 200. Otherwise the response ends in order, as Kestrel's abort would drop what is still on its way. The connection
stays in step, as what the application left of the request's body is read before the next request. Where
ASP.NET framed the chunks itself, the host adds the last chunk, which ASP.NET leaves out after a close. Over HTTP/1.x,
Kestrel 10 then closes the connection; Kestrel 2.3 can't once the head has gone out, and keeps it. ASP.NET takes this
path itself for a request body whose `Content-Length` is over `maxRequestLength`: it flushes its error page, then closes
the connection.

Kestrel checks the response head, where IIS sends on what ASP.NET gives it:

- **The reason phrase.** ASP.NET's status description becomes the reason phrase only if it is tabs, spaces and
  visible ASCII. Kestrel 2.3 and 10 write the phrase as given, so a CR or LF in an application's description would
  split the response; any other description gets the standard phrase.
- **Header values must be ASCII**, and Kestrel 2.3 also refuses a tab, so there a tab becomes a space. ASP.NET
  passes non-ASCII text on, a `Content-Disposition` file name or a cookie value say, which IIS sends as UTF-8. A
  header Kestrel refuses is dropped with a warning that names it, and the rest of the response goes out. On .NET 10,
  an application can set Kestrel's `ResponseHeaderEncodingSelector` to UTF-8 to send such values as IIS does.
- **Control characters.** With `enableHeaderChecking` off, ASP.NET passes a NUL, CR or LF in a header value on as it
  is. Headers cross the bridge length-prefixed, so each stays in its value, and Kestrel refuses that header.
- **`Content-Length`.** Kestrel refuses what a response has beyond it, at the cost of the connection. So a response ends
  where its own says, and the log has a warning. ASP.NET's error page comes there, for one, if the application has run
  out of `executionTimeout` by the time a large file has gone out.

If writing the response fails in any other way, as a file in it has become shorter, say, the client gets a 500 if
nothing has gone out yet, and an aborted connection if something has: never what looks like a whole response. Nor does
middleware before the library's take it for one, a cache say, which an aborted connection tells nothing: once ASP.NET
has ended the request, the library's middleware throws where nothing else shows that the response was cut short. A
request that has been given up (`RequestAborted`), as its client has gone or as it took the host too long, ends like
that too. If nothing has gone out by then, whoever gave it up can still answer it, as ASP.NET Core's request timeouts do
with 504.

An application may answer before it has read the body, to refuse it say, while many a client looks at the answer only
once it has sent all of it, and takes nothing of a long one until then. So once ASP.NET has ended the request, the
middleware reads the rest of the body and drops it, beside the writing of the response. Once that is complete it reads
on for up to 2 minutes, as HTTP.sys does for IIS, or 5 seconds once the host stops; then the connection closes. Kestrel
by itself would read on for 5 seconds, then close the connection, and such a client would never see the answer. On
HTTP.sys, which cuts the response short if the body is read once the last write of the response has begun, a body that
has come as long as its `Content-Length` says has ended: HTTP.sys holds it to that, and ASP.NET reads no further, so
nothing reads on for its end there (see Learned the hard way). Reading on can still cut a response short on HTTP.sys in
two cases, which are still to fix: when the application leaves some of the body, and when middleware before the library
has put a stream of its own in place of the body, as `EnableBuffering` does.

The client has to see the end of the response for that, while the request goes on. Kestrel 10 can be told that a
response is complete. Kestrel 2.3 writes the last of its own chunks only as the request ends. So there the library
frames the chunks itself, for a request with a body, if the response has neither a `Content-Length` nor ASP.NET's own
chunks. Kestrel's 5 seconds do where nothing shows the client the end, as reading on would only delay it: over HTTP/1.0
without a `Content-Length`, and behind middleware that holds the response back. Over HTTP/2 and HTTP/3 the server asks
the client to send no more instead.

A client that sends `Expect: 100-continue`, as .NET Framework's own do with every POST that has a body, may wait to be
told to send the body. Kestrel tells it as the application reads a body that hasn't come, unless the response has
started, which it looks at without a lock, as an application does one thing after the other. Here reading the body and
writing the response go on at once, and a `100 Continue` could land in the middle of the answer. So with such a client
each read of the body, and the start of the response, waits for its turn (`RequestBody.Turn`), in the order in which
ASP.NET asked for them.

Middleware may have put streams of its own in the place of the server's, to decompress, buffer or cache. What the
library knows of Kestrel's doesn't hold for those: whether there is a body, how long it is, or that the client sees the
end of a response that is complete. `ServerStream` tells the two apart, by the assembly a stream comes from.

A flush the host cannot take, out of memory say, aborts the connection, rather than the response going on without it,
and the middleware in front hears that the response was cut short, as above. If the .NET Framework side cannot hand over
the end of a response, it reports the response as failed instead, and the host cuts it short in the same way. So it does
where ASP.NET ends a request without a final flush, as one that failed on a file that is gone. After any other flush
that fails ASP.NET goes on, with its error page if the application has nothing else to send, though it may have said
already how long the chunk is that it could not finish. A client would take what follows for the rest of that, be it the
next response on the connection. So once part of a flush could not be handed over, nothing more is, and the response
ends as failed too. In any case the request ends, rather than waiting for an end that never comes.

### An application at another path than its root

System.Web has one root for an application, `HttpRuntime.AppDomainAppVirtualPath`, for as long as the AppDomain lives.
It has no counterpart to ASP.NET Core's `PathBase`, which is each request's own, and reads none of the headers in which
a proxy would tell it. `Request.ApplicationPath`, `~/`, `VirtualPathUtility`, the redirect to a login page and MVC's
`Url.Action` all start from that root. They do under IIS too, where an application is at one path, its root.

So where the browser has the application at another path, the host does what a proxy would. When a request gets to the
middleware, its `PathBase` is that path: what a proxy in front of the host has taken off, if the host has put it there,
and then whatever the pipeline has mapped. If that isn't the application's own root, the request goes to ASP.NET as
follows. So does every request to a registered application, which can then rely on the headers.

- **It is at the own root**, in `RawUrl` as in `Path`. ASP.NET writes the URLs of most server controls, a form's action
  among them, relative to `RawUrl`. With both at one root they lead to the right page from any path; with the browser's
  path in `RawUrl`, they would climb out of that to a root the browser has somewhere else. The raw URL may begin with
  all of `PathBase`, with its end only, where a proxy has taken the rest off, or with none of it, where middleware has
  set it. What gives way to the own root is the part before the path that is served. Where middleware has rewritten that
  path, it is as much of `PathBase` as the URL begins with. A URL without even the path the application is mapped at
  there wasn't the application's before, and stays as it was sent.
- **The browser's path is in `X-Forwarded-Prefix`**, and the request's address, host and scheme, as the host has them by
  then, are in `X-Forwarded-For`, `X-Forwarded-Host` and `X-Forwarded-Proto`. They replace what the client sent under
  these names, or with an underscore for a dash, as the two are one in ASP.NET's server variables.

The response goes out as ASP.NET made it, so a redirect within the application stays at its own root, even a relative
one, as ASP.NET fills in the path from `RawUrl`. The host could put the prefix there, and could have MVC write its links
for the browser's path, with the header that IIS's URL Rewrite module sends. But an application that heeds
`X-Forwarded-Prefix`, as behind any other proxy, has put it there itself. It would then be there twice, and the host
can't tell: an application at `/` may have a folder of the same name. What the library sends of itself, the redirect
from a folder's URL to the one with a slash, is for the browser's path.

### Threads

A page holds its thread while its code runs, and most of that time it waits, for a database say. So an application's
code runs on dedicated threads, which run nothing else (`ApplicationThreads`), and so does its start-up code, unless the
application starts with the pipeline, which that is there to wait for. On any others it would hold something up.

- **The server's** are what the middleware runs on, and with those in pages nothing else is served. On .NET 10, with two
  processors and 100 pages at once that sleep for a second, an endpoint of the host's took 7 seconds to answer.
- **.NET Framework's thread pool** is where IIS has ASP.NET run. In a .NET Framework process it is the server's too. And
  the tasks that pages start run there, for which some wait, as with `client.GetStringAsync(url).Result`. What a thread
  of the pool starts goes into a queue of that thread's, from which others take only once the queue for everything else
  is empty. So with requests waiting in that one, no thread gets to the tasks the running ones wait for: with four
  processors and twelve clients, pages like that were not answered at all. The queue for everything else is the
  AppDomain's, which `QueueUserWorkItem` always uses: each AppDomain has one of its own, and the pool hands its threads
  to the AppDomains in turn. Besides, once there is a thread for each processor, the pool adds one or two a second at
  best.

An application whose `Threads` is `ThreadPool`, not the default `Dedicated`, has its requests run on the host's thread
pool all the same, as under IIS, and asks with `MinPoolThreads` for enough threads for the pages that block (see On the
thread pool).

A dedicated thread is there at once. One with nothing to run waits 20 seconds for something, and the last to begin
waiting goes first, so there are about as many as the last while has needed. They are the process's, for all its
applications. What runs on one has the execution context of whoever asked for that, and so impersonates whom the host
impersonates. What that context holds stays on the host's side: an `AsyncLocal`, the logical call context, and the
record of whom the thread impersonates, which is what an execution context flows. The call into the application's
AppDomain keeps only the thread's token. So a page runs as whom the host impersonates on that thread, but a task it
starts, or what it does after an `await` that goes on on another thread, runs as the host, unless .NET Framework's
`alwaysFlowImpersonationPolicy` has the token itself flow. For an application with `<identity impersonate="true"/>`,
ASP.NET impersonates the request's account in the host's place on each thread it enters (tested on the request's thread
alone, and without middleware that impersonates). Only an application and an overlapped application's recycle start in
no context: the application, as it is not to start as the user whose request happens to be the first, and the recycle,
which warms the next AppDomain up, as under that policy it would otherwise do so as whom the page that unloaded the last
impersonated. The recycle's thread starts in none, as every dedicated thread does
(`ApplicationThreads.StartInNoContext`): tried under the policy without that, in both thread modes, the next AppDomain
warmed up as that account.

How many requests may hold a thread at once is counted for each AppDomain (`HostSlot.TakeThreadAsync`), up to
`MaxConcurrentThreads`. The other requests wait without a thread, and if the AppDomain begins to unload before it is
their turn, they go on to the next one. With one count for the process, pages that hang in an AppDomain that is going
would keep those of the next from running, and a recycle wouldn't help; nor would its warm-up (see Overlapped recycling)
get a thread. With `ThreadPool` the threads counted are the pool's, and the next AppDomain's are the same pool's as
those the hung pages hold, so a recycle helps only as far as the pool has threads to spare.

The default, 100 per processor, is what .NET Framework's pool is limited to in IIS's classic pipeline. In its integrated
one the limits are so high, 5,000 requests per processor, that what counts is how slowly the pool grows. With threads
that are all there at once the limit has to count, as each takes memory: on .NET 10, the .NET Framework runtime commits
the whole stack of a thread that enters it, which would be 1.5 MB, 1.6 GB for 1,000 waiting pages. In a 32-bit process
such threads had taken all the address space at some 550 waiting pages, and the process ended. So they have half a
megabyte, as IIS gives a thread in a 64-bit process, and 1,000 waiting pages take 0.6 GB. That is twice what IIS gives
one in a 32-bit process, where the default is 500 at most. With `ThreadPool` the threads are those of the host's pool,
with the host's default stack: on .NET 10, 1.5 MB each, all of it committed, so a 32-bit .NET 10 host can't use
`ThreadPool`. `DOTNET_Thread_DefaultStackSize=80000`, hexadecimal, in the host's environment gives 512 KB to each thread
that .NET 10 starts, all but the process's first ([Memory](threads.md#memory)). Processors are counted as ASP.NET counts
them, those the process may run on, which on .NET Framework `Environment.ProcessorCount` doesn't.

ASP.NET's own queue, in the classic pipeline, which this is, would hold requests back too: while fewer than 88 of the
pool's threads per processor are free, or 76 for a client on the same computer, as under IIS each would take one. Here
none does, except with `ThreadPool` on a .NET Framework host, where `MinPoolThreads` gives the pool threads for them;
and in either mode the host sees to how many run at once. So they go past that queue, to the method it hands its
requests to (`HttpRuntime.ProcessRequestNow`).

Its limit stays: as many requests may wait for a thread as `appRequestQueueLimit` lets wait in that queue, 5,000 by
default, and the rest get 503. And one whose client gives up stops waiting. Without both, while an application's pages
hung, 12,000 clients that each sent 50 KB and gave up left more than a gigabyte behind.

An application can change the thread it runs on, for whatever runs there next: another request, or with `ThreadPool` the
server's own code. Under IIS the thread is put back; here the entry points of the .NET Framework side do that
(`ApplicationThread`), in either mode. A thread's name, for one, can be set only once. And after a page that
impersonates a user and forgets to undo it, the next request would run as that user. ASP.NET itself puts back a
principal and a culture that a page sets, though the culture as the one it read: so a thread with no culture of its own,
which has its AppDomain's default (`CultureInfo.DefaultThreadCurrentCulture`, or else the user's), keeps the default of
that moment from then on, whatever the default becomes. That happens to the thread that runs `Application_Start`, which
may set the default. ASP.NET doesn't put back a culture that the application's `Init` sets, as ASP.NET makes it an
`HttpApplication`; and where the thread had no `SynchronizationContext`, ASP.NET leaves a plain one for the rest of the
call, which `AsyncOperationManager` puts there as ASP.NET saves the thread's: it lives in the call's `ExecutionContext`,
which the runtime discards as a call into the application's AppDomain returns. So those are put back too: the thread's
own cultures, none included, which the setter can't put back, Windows' locale for the thread, which setting a culture
sets as well, and the `SynchronizationContext`.

The tests compare the thread before and after every call that hands ASP.NET a request (`ThreadSnapshot`): what Windows
keeps of it, and what the caller's runtime does, which on .NET Framework is ASP.NET's too. The host logs at Error what a
call left changed, and the test whose host it is fails. A call that crosses into another AppDomain shows no change to
what the `ExecutionContext` holds, as the runtime puts that back as it returns, so the comparison doesn't see the plain
`SynchronizationContext`; and on a .NET 10 host it sees only .NET 10's view of the thread, though a culture that .NET
Framework's code sets shows in Windows' locale for it. The call that starts an application isn't compared, as reading
`Thread.CurrentPrincipal` there could change what its start-up code sees: a test checks the thread's name, priority and
background flag after that code instead.

Some applications even abort the thread, to end a response as ASP.NET's own `Response.End()` does. ASP.NET cancels only
its own aborts. Any other goes on at the end of each `catch`, however much that catches: it would leave the entry point
for native code, which ends the process on .NET 10, and go through the host's code on .NET Framework. So the entry
points cancel it, as IIS's does.

Such an abort may also come too late: once the request has ended, from a thread that watches over it, say. So may an
interrupt, which has the thread's next wait throw. Under IIS the thread's next request bears either. On .NET Framework
either strikes a dedicated thread as that waits for its next request, and ends it; what it has been given meanwhile goes
to another.

On .NET 10 such a thread waits outside the .NET Framework runtime, where neither reaches it, so both wait for the thread
to call in again, for its next request, which may be another application's. An interrupt left behind like that is
cancelled as that request starts (`ApplicationThread.Enter`), before anything in it can wait. An abort is raised as
the thread calls in, before any code of the .NET Framework side's runs, and comes out into the host as an exception.
The .NET Framework side marks a request as taken (`NativeRequestReader.Take`) only as it hands it to ASP.NET, so the
host knows that this one got nowhere, and hands it to a new thread. The application's `Thread.Abort` of the idle thread
waits until then, or until the thread ends, up to the 20 seconds it idles. For it to return at once, idle threads would
have to wait inside the .NET Framework runtime, as they do on .NET Framework, through a call into it that only .NET 10
would make. An abort or an interrupt that comes once that request has begun, past `ApplicationThread.Enter`, is that
request's, as under IIS.

`AbortThatComesTooLateCostsNoOtherRequest` has the application abort or interrupt the thread once the test's own
middleware, ahead of the mapping, has seen its request end. It used to abort 50 ms after the page asked for that, and
when the processors were busy, that struck the page itself, on either target, while ASP.NET still ran it.

An application that starts, or recycles, holds nothing else up either, however long it takes. Of the requests that find
no AppDomain, one has it created, on a dedicated thread in either mode, and the others wait for that one without a
thread (`GetHostAsync`). With a thread of the server's each, 64 requests for an application that was starting kept the
server from taking any more for as long as it took. Nor does a request take a thread to find that there is no AppDomain
to be had, after a failed start say: a busy site with a typo in its `web.config` had thousands within seconds.

On .NET Framework's pool remains what follows an `await`, and the tasks, and with `ThreadPool` on a .NET Framework host
the requests themselves. Each time ASP.NET comes up in an AppDomain it sets how many threads that pool starts without
delay, for the whole process: one per processor. An application may have raised that, or a host on .NET Framework, and
the step `KeepLimitsOfThreads` puts it back once the AppDomain has been created, and no lower than the most
`MinPoolThreads` of the process's applications once an application's requests run on the pool (see On the thread pool).
ASP.NET also sets the most threads the pool may have, to 100 per processor, and once an application's requests run on
the pool, the step puts back the most it had apart from ASP.NET too (see On the thread pool). While an AppDomain is
created, the pool has ASP.NET's minimum, and ASP.NET's maximum too unless a thread of the pool begins or ends a wait for
a client meanwhile (below): once an application's requests run on the pool, that puts back the maximum, but not the
minimum.

A thread may also wait for the request's client, to send more of the body or to take more of the response. With
`Dedicated` that thread is a dedicated one, and holds up nothing else. But what follows an `await` may do it on the
pool, and as many slow clients as there are processors would then hold up everything else there, and on .NET Framework
the server too, which could not even read what they wait for: 40 uploads of 200 KB at once took 14 seconds. So whenever
a thread of the pool begins to wait for a client, and when it has done, ASP.NET's side says so (`ThreadWaits` in the
bridge table), and `ThreadPoolLimits` raises the pool's minimum and its maximum by one meanwhile, up to 100 per
processor. The limits are the process's, whatever the AppDomain, so that is in the default one. ASP.NET sets them too,
and so may the host and the applications: what has changed since `ThreadPoolLimits` last looked is theirs, and its own
comes on top. With `ThreadPool` a page waits on a thread of the host's pool: on a .NET Framework host one of .NET
Framework's, made up for as any other, and on a .NET 10 host one of .NET 10's, which nothing makes up for (see On the
thread pool).

### On the thread pool

With `SystemWebThreads.ThreadPool` an application's requests run on the host's thread pool, as under IIS. On .NET 10
that is .NET 10's pool, not the .NET Framework pool that the application's own code calls `ThreadPool`; on
.NET Framework it is the process's one pool. A request runs on the server's thread that brings it, with nothing handed
over, or, if it has waited for something first, on another of the pool's. The option is read as the application is
mapped, and `SystemWebApplication.Threads` keeps it: what was checked then is what runs. Once ASP.NET has first come up
for the application, the log says which threads run its requests, how many at once, and, when they are the pool's, what
its limits are by then (`LogThreads`).

- **The call.** `DispatchAsync` calls into the AppDomain (`Call`) right on the thread that runs the middleware. If the
  request has waited for something on the way, though, for the first part of its body, for an AppDomain or for its turn,
  what follows the `await` may run on whatever thread ended the wait: an I/O thread of the server's, say, and the page
  would hold that thread. So such a request first yields (`Task.Yield`), and calls from a thread of the pool's. Only
  then does it count as a call into the AppDomain (`HostSlot.TryEnter`), and one whose client has gone meanwhile doesn't
  run.
- **Start-up, retries and the warm-up.** The application's start-up code, its `PreApplicationStartMethod` and
  `AppInitialize`, runs on a dedicated thread in either mode, as above; `Application_Start` comes with an AppDomain's
  first request, on that request's thread. Once an attempt to hand a request over has failed, each attempt after it goes
  to a new dedicated thread, rather than one that application code has run on (`CallOnDedicatedThreadAsync`). The
  warm-up of an overlapped recycle runs on the pool (`IsWarm`), as its first request would otherwise run on the
  recycle's own thread, which is to watch them.
- **The count** is the same (`HostSlot.TakeThreadAsync`, above). It bounds how many of the pool's threads one
  AppDomain's pages hold, not how many the process's do: two applications, or the two AppDomains of an overlapped
  recycle, have a count each. So what keeps pages from holding every thread that .NET Framework's pool may have is done
  at the pool, below.
- **The minimum** is what the applications on the pool ask for with `MinPoolThreads`, the most of them, as the pool is
  the process's ([The thread pool's minimum](threads.md#the-thread-pools-minimum)). The most stays for the life of the
  process (`ThreadPoolMinimum.Most`): an application that stops leaves the pool's threads as they are, and lowering
  them would race the others' pages. Under `Dedicated` the option is refused, in `SystemWebApplication`'s constructor,
  rather than ignored: such pages hold no thread of the pool's, and a minimum asked for them would hide only that the
  option does nothing. A host's own `SetMinThreads` before the mapping works too.
- **On .NET 10** `ThreadPoolMinimum.Add` sets .NET 10's pool as the application is mapped, once every check that may
  refuse it has passed and before its first AppDomain: the application's own ask, if the pool has less, and no more than
  the maximum, which is the host's. It never lowers the minimum, nor raises the maximum. `SetMinThreads` refuses a
  minimum above the maximum, so with a lower maximum the pool starts as many threads as it may have, as on .NET
  Framework; with a minimum forced on the pool, by `System.Threading.ThreadPool.MinThreads` in `runtimeconfig.json` or
  `DOTNET_ThreadPool_ForceMinWorkerThreads`, it refuses any other; and the Windows thread pool, which a process may run
  on instead, reads a minimum of 0 and refuses any. So it reads the minimum back, and logs what the pool kept as a
  Warning, with the reason that what it reads points to.
- **On .NET Framework** the host doesn't set the pool. `ThreadPoolLimits`, in the default AppDomain, takes any change it
  finds for the host's or an application's, so an `Application_Start` that set less after it would win for good; a
  higher minimum needs the maximum that it puts back first; and it holds a lock of its own, which a change from the host
  would race. So `ThreadPoolLimits.Keep` asks the host for the most that applications ask for, each time ASP.NET has
  come up, under that lock: through the bridge's `MinPoolThreads`, which answers with `ThreadPoolMinimum.Most`. A value
  handed over with `CreateHost`, in the host table, would be read before the lock: with two hosts in the process, the
  AppDomain of one could take it after that of another, created since for an application that asks for more, and put
  back the lower one. `Keep` puts back no lower a minimum (`floor`), with the room for the waits for clients on top,
  once an application's requests run on the pool (`keepsMaximum`), as the pool's maximum is ASP.NET's until then, and
  would refuse it. It raises no maximum for it, and asks for no higher a minimum than the maximum, which the pool would
  refuse whole, the one for I/O with it, and keep the one per processor that ASP.NET set: so with a lower maximum the
  pool starts as many threads as it may have, and a pool that keeps less is logged once, as when it keeps less for the
  waits for clients. The host's latest value counts, not the most it has said, which lets a test put it back.
- **The maximum, on .NET Framework.** ASP.NET sets the most threads the pool may have to 100 per processor as it comes
  up in an AppDomain, as many as `MaxConcurrentThreads` lets into one by default in a 64-bit process. In a test, with
  the maximum left at that, pages took every thread, and nothing else ran, the server included, until something raised
  it. So once an application's requests run on the thread pool of a .NET Framework host, `ThreadPoolLimits` puts back
  the most the pool had apart from ASP.NET (`outsideMaximum`), whichever application ASP.NET comes up for after that,
  for as long as the process runs (`keepsMaximum`). A change to the maximum that it finds while ASP.NET comes up
  (`starting`) it takes for ASP.NET's, and any other for the one to keep. So a change that the application's own
  start-up code makes, in a `PreApplicationStartMethod` or `AppInitialize`, is ASP.NET's too, as is one that code
  anywhere makes while another application's AppDomain comes up. Once it has put the maximum back, it takes that for the
  maximum it found (`maximum`), as it does the minimum, so that only a change counts the next time. It asks for 32,767
  threads at most (`MaxPossible`): the pool can have no more, and takes a higher maximum without a word. Each time it
  puts the maximum back, the .NET Framework side says so at Information.
- **Its test** is `PagesThatTakeAllThePoolsThreadsHoldUpNothingForGood`. On one processor, for which ASP.NET keeps the
  pool to 100 threads, a hundred pages on the thread pool run at once, and each then waits for a task of its own. Beside
  them are an endpoint of the host's and two applications on dedicated threads, one that ASP.NET came up for before and
  one that it comes up for meanwhile: the endpoint and the latter are to answer while the pages wait, the pool is to
  allow more than 100 threads, and the pages are to answer once let go. The test's own code runs on the pool too, so a
  thread of its own does the asking.
- **`RequestsOnFrameworkPool`**, a field of the host table, is how the .NET Framework side learns that an
  application's requests run on its pool. The host sets it before each `CreateHost`: 1 for an application with
  `SystemWebThreads.ThreadPool` on a .NET Framework host, and 0 for any other, as always on .NET 10. `HostBridge` reuses
  the table of an attempt that came to nothing, which keeps what that one had, so it is set every time.
  `KeepLimitsOfThreads` hands it to `ThreadPoolLimits.Keep`.
- **Waits for the client, on .NET 10.** `HostRequest.Wait` reports a wait (`ThreadWaits`) only for a thread of .NET
  Framework's pool (`IsThreadPoolThread`). A page on the thread pool of a .NET 10 host waits on one of .NET 10's, which
  nothing makes up for. That is left as it is, and documented ([Waits for the client, on
  .NET 10](threads.md#waits-for-the-client-on-net-10)): the host counts such pages in its pool's minimum. What ends such
  a wait runs on that pool too, `RequestBody` reading on and the `ResponseWriter` sending, so more such pages at once
  than the pool has threads wait for threads that they hold, however fast their clients. In the tests, 50 uploads at
  once that read past the read-ahead, with the pool at its default minimum of 16 threads, on a machine mostly over 80%
  busy, held up the whole process for minutes: all 44 threads that the pool had by then were in calls into ASP.NET, 36
  of them the uploads'. On a machine that busy, with all its threads held, .NET 10's pool adds a thread only once
  nothing has been taken from its queue for as many seconds as it has threads, as its source has it
  (`SufficientDelaySinceLastDequeue`). .NET Framework's does the same while the processors that the process may run on
  are that busy, by the source of the native pool that .NET Core took from it. The tests count such pages in the
  minimum, as a host does.
- **A pool that keeps what is queued to it waiting** is logged, as nothing else shows it: the server stops taking
  requests and sending responses, with nothing in the log. On a .NET 10 host the host watches .NET 10's pool, from the
  first mapping of an application on the thread pool (`ThreadPoolProbe` on the host's side), and logs when what it
  queues there waits over a second, in the log of the host that started last, as the pool is the process's. .NET
  Framework's pool has a queue for each AppDomain (see Threads), so what is queued in one never waits behind what
  another has queued, only for its turn: a probe that queues in the default AppDomain alone never sees an ASP.NET
  AppDomain's work wait (see Learned the hard way). So the .NET Framework side's `ThreadPoolProbe`, one thread of its
  own in the default AppDomain, watches the queue of each ASP.NET AppDomain that the library created, on either host,
  and logs a wait there over two seconds with the AppDomain's token, in the log of its application's host. On a .NET
  Framework host it watches the default AppDomain's queue too, where the server's own work waits, and the requests of
  the applications on the thread pool after their `Task.Yield`, and logs a wait there in the log of the host that
  started last. The host says which it is with `ServerOnFrameworkPool`, a value at the end of the bridge table that it
  sets before `Bootstrap`, as it sets `RequestsOnFrameworkPool` at the end of the host table before it creates an
  AppDomain: on a .NET 10 host that queue holds none of that work, and would only ever show the pool's turns. Each
  queue's wait is logged once while it lasts, at most once a minute for that queue, and then how long it waited. Each
  Warning says, when the host can tell, how many calls into ASP.NET run then, in every AppDomain of every application,
  and an AppDomain's how many into it: the host's own counts (`HostBridge.ActiveCalls`, and the slot's), which the .NET
  Framework side asks for through the bridge table (`CallsInside`, with the AppDomain's token, or 0 for all), as it
  learns from nothing else whether those are the pool's threads that are taken. An AppDomain's line names
  `MinPoolThreads` for an application whose requests run on the pool (its own `RequestsOnFrameworkPool`), and the host's
  once any does (`ThreadPoolLimits.RunsRequests`); `SetMinThreads` in `Application_Start` otherwise; and in place of
  either, with every thread the pool may have busy, awaiting rather than blocking.
- **Two seconds,** for .NET Framework's queues, not one. While the processors are less than 80% busy the pool adds a
  thread about once a second, and hands each to the next AppDomain that has work queued, so a queue with nothing ahead
  of it waits about that long for each AppDomain whose work holds threads: up to 995 ms in a test, with one. At one
  second, every idle application would log whenever one application's pages held the pool. With two or more such
  AppDomains, or busier processors, such a queue passes two seconds too, and its line, which is true, counts the other
  queues that have waited a second or more: each has a mark that a wait of a second sets, still waiting or run, and a
  run within a second clears, so that a queue that only takes its turn counts those it takes turns with. Its wait in the
  end, about a second for each such AppDomain, tells it from a queue with work ahead of it, which waits tens of seconds;
  with the processors 80% busy or more, the pool adds a thread only after as many seconds as it has threads, and a turn
  alone can take that long too.
- **How the probe looks into an AppDomain.** Each `NativeHost` has a `PoolQueue`, and the probe calls the `NativeHost`
  by remoting, off the request path, as `ForgetUnloaded` calls `Ping`. A call across AppDomains runs on the calling
  thread: inside the AppDomain, on the probe's thread, it queues nothing to that AppDomain's own queue (`QueueInPool`,
  with `ThreadPool.UnsafeQueueUserWorkItem`, which always uses the calling AppDomain's), one at a time and a second
  after the last ran, or returns when that ran (`RanInPool`). Both times are the `Stopwatch`'s, one clock across the
  process's AppDomains, and the probe reads its own before it asks, so the call's own time never counts as waiting. The
  calls wait for nothing, take no lock they could wait on, and neither log nor call the host: the lines are logged from
  the default AppDomain, with the AppDomain's token. That is two calls a second for each AppDomain, some 6 µs each (see
  Learned the hard way), and a thread of the pool woken once a second. `CreateHost` registers the AppDomain with the
  probe once the steps have returned, so after `OneAtATime` has let go of its lock: under that, the `NativeHost` only
  allocates its `PoolQueue`, which waits for nothing. As the AppDomain unloads, its `DomainUnload` handler sets the
  `NativeHost`'s mark that it is unloading, before `HostUnloaded`: from then on both calls return at once and queue
  nothing, and the probe forgets the AppDomain, as it does one that a call finds gone, with `AppDomainUnloadedException`
  or `RemotingException`. It calls by remoting rather than through an entry of the host table, as a remoting call into
  an AppDomain that has unloaded fails with an exception, while a native pointer into it must never be called after
  `HostUnloaded`, which only the host's own counting of its calls makes sure of (`HostSlot`). Its thread starts in no
  context, as a dedicated one does (`ExecutionContext.SuppressFlow`), so that its calls carry nothing of `Bootstrap`'s
  caller's. .NET Framework gives a new thread the principal of the thread that starts it all the same, and a host's
  logger may bind one by reading it, and remoting would carry it on every call (see Learned the hard way): so each look
  clears the thread's principal first, and logs last.
- **Kestrel's inline scheduling is refused** (`SystemWebRuntime.RefuseInline`). On .NET Framework that is 2.3's
  `Inline`, with which the server's threads are Kestrel's I/O threads, and a page that writes more than the connection
  takes at once would wait for room on the very thread that would make it, and stand still for good. Kestrel fixes its
  `ApplicationSchedulingMode` as the host builds it, before the pipeline that maps the application, so the mapping fails
  at once, before the application starts. On .NET 10 it is the sockets' `UnsafePreferInlineScheduling`, read from their
  options at mapping too. A request that waited for nothing then calls into ASP.NET on the thread that read it, and a
  page that waits for more of its body waits for that thread. Tried with the check bypassed and `UploadReadAheadSize` at
  0, a body sent in two parts stood still until Kestrel gave the request up after 5.4 s (`MinRequestBodyDataRate`), and
  the application answered 408. With the default read-ahead, the request had waited for the body, so it called from a
  pool thread and was answered. Whether a request waits depends on how much Kestrel reads at once, which is its own
  affair, so the check goes by the option; nor would Kestrel see meanwhile that the client has gone (untested). A server
  of another kind, or one that wraps Kestrel, isn't checked.
- **HTTP.sys's inline scheduling is allowed:** `UnsafePreferInlineScheduling`, under which a page runs on the thread
  that read its request, unless the request waited first. HTTP.sys reads the rest of a body by I/O of its own: tried as
  above, each upload was answered, the one with no read-ahead included. It is not tested under load, nor run by the
  suite. By its source, HTTP.sys then runs at most `MaxAccepts` requests at once, 5 per processor by default, so that
  many pages that block would stop it taking others: untested.
- **A 32-bit .NET 10 host can't use `ThreadPool`.** `SystemWebApplication`'s constructor refuses it: the .NET Framework
  runtime commits all the stack of a .NET 10 thread that enters it, 1.5 MB by default, and some 550 such threads took
  all the address space (above). The dedicated threads have 512 KB, so such a host keeps `Dedicated`, or runs as a
  64-bit process.
- **The tests.** `SYSTEMWEB_TEST_THREADS=ThreadPool` runs the whole suite with `ThreadPool` as every application's
  default, unless a test maps one otherwise (`Suite.Threads`, which `SystemWebRegistration.DefaultThreads` applies
  before the mapping's `configure`). A value other than `ThreadPool` or `Dedicated` fails the run. CI runs the suite
  both ways on both targets. Tests whose pages block give the pool a minimum under `ThreadPool`, as a host would
  (`PoolMinimum`), from the host's code, which puts back what the pool had after the test, as `MinPoolThreads` doesn't,
  and `ThreadSnapshot` compares the pool's threads as it does the dedicated ones. `ThreadPoolTests` maps
  `MinPoolThreads`, and then puts the pool's minimum back itself (`ThreadPoolMinimum.Reset`, and on .NET Framework an
  AppDomain created with no minimum, so that `ThreadPoolLimits` takes the floor back to 0). Its test of an AppDomain's
  queue in .NET Framework's pool, on both targets, has a page keep a few more items queued in its own AppDomain than
  have begun, each holding its thread once it begins (`keep=` of the test site's `Thread.ashx`): what the probe queues
  there waits behind them at any size of the pool, so no maximum is lowered, and the test needs no wait for the minute,
  as each AppDomain has a limit of its own. Its tests of the host's queue, in .NET Framework's pool on a .NET Framework
  host only and in .NET 10's pool on .NET 10, starve the pool once the minute has passed since whatever test's Warning
  was logged last, as those probes log at most once a minute for the process. They starve it from a thread of their own,
  which keeps work queued that what the probe queues waits behind.

### Who is asking

IIS tells ASP.NET which Windows account has signed in, by the account's access token, and what certificate the client
has. Here the host signs users in and asks for certificates, in its middleware or its server, and the library passes on
what came of it.

- **The account** is the first `WindowsIdentity` that is authenticated among the identities of the request's user, as
  Negotiate authentication and HTTP.sys set it. A server has no other kind of user to give ASP.NET, so one that signed
  in with a cookie, say, is nobody. The host passes on a handle to the account's token, and ASP.NET's side makes one of
  its own of that before the call returns, as whoever signed the user in may close it while the application still has
  the request. Until then the host holds on to the handle, which goes as a number: the request may wait for an
  AppDomain to start, or for a thread, while middleware that has already let go of the account would close the handle,
  and Windows could give its number to another. No thread can impersonate a primary token, such as a process has, so of
  that it makes one that can be.
- **Where nobody has signed in**, ASP.NET gets the token of the host's own account, as it gets from IIS that of the
  account set for anonymous users. It makes `LogonUserIdentity` of it, which then isn't authenticated, impersonates it
  if the application has it impersonate, and checks the permissions of files with it. `FileAuthorizationModule` takes
  any method but `GET`, `HEAD`, `POST` and `OPTIONS` to write to the file it names: so a `PUT` to an `.ashx` which that
  account may not write to gets a 401, as it does under IIS.
- **The certificate** goes along whole, and ASP.NET's side works out from it what IIS says about one, once something
  asks. `ClientCertificateTests` has IIS's answers for two: names with their parts in the certificate's order, the
  serial number with the zero byte that tells it from a negative one, and, as `CERT_COOKIE`, the SHA-256 hash of the
  issuer's name in the system's code page and the serial number, least significant byte first. `CERT_FLAGS` says the
  certificate is there and valid, as the server would not have let it in otherwise.
- **HTTP.sys's server on .NET Framework** asks the client for a certificate as soon as anything reads its feature, for
  each request anew. So the host leaves that one unread, and gets the certificate from the feature that the
  application's middleware sets in its place, if it does.
- **Server variables** that ASP.NET can't work out come from the worker request's `GetServerVariable`. What TLS uses,
  and the server's certificate (`HTTPS_KEYSIZE`, `HTTPS_SERVER_SUBJECT` and so on), only Kestrel 10 tells, over HTTP/1.1
  and HTTP/2; HTTP.sys on .NET 10 has the first of them. `INSTANCE_ID` and `INSTANCE_META_PATH` are empty, as there is
  no site of IIS's to name, and so are those that IIS has beyond ASP.NET's own list, such as `UNENCODED_URL`.

## Recycling

ASP.NET unloads an AppDomain when `web.config`, `bin` or `App_Code` change. Calling a function pointer into an
AppDomain that has unloaded would end the process, so `HostSlot` counts the calls into each AppDomain that are under way:

- **When ASP.NET stops the `NativeHost`**, as it unloads the AppDomain, `NativeHost.Stop` calls the host's
  `HostStopping`. The slot is retired, so no new call starts, and the host returns how many calls are still running.
  A `Release` already on its way, from the last call out of a slot that a refused request retired first, counts as one.
- **Releasing the AppDomain.** If no calls are running, the AppDomain unregisters at once; otherwise the last call to
  return calls `Release`.
- **A request that takes longer than ASP.NET waits.** ASP.NET waits for the `NativeHost` no longer than
  `hostingEnvironment`'s `shutdownTimeout`, 30 seconds by default. For its own requests it then waits as long as they
  take, so none is ever cut short, but a quarter of a second after the last has ended it unloads the AppDomain, and the
  call that brought that request has to get out, and the host's `Release` in and out, within it. So `LastCall` takes the
  place of ASP.NET's last step (`HttpRuntime`'s `_appDomainUnloadallback`), which waits for the requests, ends the
  application and unloads the AppDomain, and runs that only once the last call has returned.
- **Refused requests.** A request that reaches an AppDomain whose `NativeHost` ASP.NET has stopped is refused. That
  retires the slot from the host's side, and the request is retried on a new AppDomain.
- **Unloaded.** `HostUnloaded` arrives from the AppDomain's `DomainUnload` event.

The application's next request creates a fresh AppDomain, whatever `StartImmediately` says, under the same app ID,
unless the application recycles overlapped (below), and has one by then. Requests during a recycle don't fail (the tests
send 250, in five bursts of 50 concurrent requests), and a request already running in the old AppDomain finishes there.

ASP.NET decides to unload an AppDomain, and sets its `ShutdownReason`, some time before it takes the AppDomain out of
ApplicationManager's table, and it stops the registered objects only after that. Usually the gap is a moment. With
`<httpRuntime waitChangeNotification="…" maxWaitChangeNotification="…" />`, meant for deployments that copy many files,
it is as long as those say: ASP.NET waits for the changes to settle, up to `waitChangeNotification` seconds after the
first and no more than `maxWaitChangeNotification` in all, before it takes the AppDomain out, and it waits as long
after an `HttpRuntime.UnloadAppDomain()`. Under IIS the old AppDomain serves all the while, as IIS sends it requests
until ASP.NET stops its `ISAPIRuntime`, and so it does here: the `NativeHost` refuses requests only once ASP.NET has
stopped it. By the time the host asks for a new AppDomain, the old one has left the table, and its app ID is free.
The tests send requests while ASP.NET waits 12 seconds, and the old AppDomain answers them.

The host checks all the same. With the `ISAPIRuntime` gone, nothing would tell `CreateObject` that an AppDomain is
still registered under the app ID, and the new object would land in it. So `CreateHost` looks first, and again under
the lock it creates under. If an AppDomain is still registered, one a host before this one left, say, which ASP.NET
keeps in its table while it waits out a change, or one let go as it was created whose shutdown began on the thread
creating it, which stays there until it unloads, it creates nothing, tells that AppDomain to go should ASP.NET not have
decided to unload it at all, and returns. The host looks again every 20 ms, without taking the lock, so other
applications go on creating theirs under it; the application never moves to another ID. If the old one is still
registered 10 seconds after the first attempt that found it, the request that waited gets 503, as a refused one does,
and so does each request after it, at once, until the old one has gone, for which the host looks once a second at most.
A mapping with `StartImmediately` waits as long, and then goes on without an AppDomain rather than fail: nothing is
wrong with the application, and a request creates one once the old one has gone. If the application stops meanwhile, it
stops waiting.

A new AppDomain may also begin to leave the table as it is created, before its `NativeHost` is put in it: a change made
while it was being created, a deployment's to `bin` say, or start-up code that unloads it, has ASP.NET unload it at
once. It is let go, and another created straight away, or, if the first is still registered (see Starting), as soon as
it has unloaded; it is never handed a request. Start-up code that changes what ASP.NET watches, `bin`, `App_Code`,
`App_Browsers` or `web.config`, or that always unloads the AppDomain, would have every new AppDomain go that way, so
after three in a row the request gets 503, and for the next 5 seconds so do the application's other requests, rather
than each costing more AppDomains; the warning in the log names the likely cause. At startup, with `StartImmediately`,
`MapSystemWeb` fails instead: after three, nothing says that the next would last.

Creating an AppDomain can still fail:

- **ASP.NET cannot initialize the application**: `web.config` does not parse, a setting is refused, `App_Code` doesn't
  compile, a start-up method throws. `CreateObject` is called without `throwOnError`, so the AppDomain stays: ASP.NET
  answers its requests with the error and unloads it itself. After most errors it keeps the AppDomain, and the error,
  for 10 seconds. After one in its own first step, initializing the AppDomain's hosting, on the configuration mostly
  (`HttpRuntime.HostingInitFailed`, which the `NativeHost` reads by reflection), it unloads the AppDomain as soon as it
  has answered a request, and the next AppDomain would fail the same way. So once it has, the application's requests
  get 503 until 5 seconds after that AppDomain was created, and AppDomains are tried one per 5 seconds until the error
  is fixed, rather than one per request. (IIS answers a `web.config` that does not parse itself, with 500.19, and
  creates no AppDomain at all.) At startup, with `StartImmediately`, the library unloads it at once and `MapSystemWeb`
  fails instead. Such an AppDomain gets no values from the host, neither the application's nor a request's, which
  `HostingEnvironment.InitializationException` decides. ASP.NET answers in the application's place there, and a value
  could only do harm. ASP.NET puts `bin` on an AppDomain's path once it has read the configuration, so with a
  `web.config` that does not parse, no type loads from there. An application value that failed for that would hide
  ASP.NET's error from the log. A request value would keep each request from ASP.NET, which unloads the AppDomain only
  after one, and the application would stay down even once the file is mended.
- **An application value can't be deserialized**, as the library that has its type isn't in `bin`, say: the creation
  fails (see Starting). But partway through a deployment there may be an `App_Offline.htm`, which ASP.NET is to answer
  with meanwhile, and a value must not keep it from that, nor a request value each request. ASP.NET looks for the file
  only at an AppDomain's first request, as it begins what it leaves until then of initializing the application, and does
  once. (It doesn't look in an application that it failed to initialize before that: the error is its answer there, with
  the file or without.) So if a value fails, and the file is there, the library has ASP.NET do that part at once, by
  reflection (`HostingInternals.IsOffline`). If ASP.NET finds the file, it keeps it, and answers every request of the
  AppDomain with it. The application then goes without the values, and its AppDomain counts as created, though ASP.NET
  keeps the file as an initialization error. If ASP.NET doesn't find it, as it has just gone, or is larger than the
  megabyte that ASP.NET takes, the value's failure stands. The library doesn't go by the file itself: were that gone by
  the time ASP.NET looked, the application would run without its values, its one `Application_Start` included, and
  nothing would say so. In an AppDomain that has had its first request, ASP.NET has looked already, and doesn't again. A
  request value that fails there fails its request, whether the file has come since or not. Without the file, the
  library leaves ASP.NET alone: the rest of that part may run code of the application's, as it makes objects of types
  that `web.config` names, and the AppDomain is about to go.
- **The AppDomain refuses the library**: ASP.NET runs the application in partial trust (`<trust level="Medium" />`),
  where an assembly from outside the application's folder and the GAC may not load: loading it from its file demands a
  permission the AppDomain's grant set lacks, a `SecurityException`, or in the legacy CAS model the AppDomain's policy
  gives it no permission to run, a `FileLoadException` from a `PolicyException`. `CreateHost` logs the refusal, shuts
  that AppDomain down and returns `PartialTrust`, for which the host throws a `NotSupportedException` that says partial
  trust isn't supported, and the request that tried gets 500. For the next 5 seconds the application's requests get
  503, rather than each starting another attempt. At startup, with `StartImmediately`, `MapSystemWeb` fails instead.

When the host stops, after the server has stopped taking requests, each application's AppDomain is unloaded
(`StopHost`), and the host waits for `HostUnloaded`. `ShutdownTimeout` bounds the whole stop, the wait for an
AppDomain still being created included; that AppDomain is unloaded as soon as it exists, and if it was let go as it was
created, no other is created after it. An AppDomain whose change ASP.NET is still waiting out goes only once that wait
is over, which may be after the timeout.

A host may also be disposed of without having stopped, most often as it failed to start once its applications had. Its
`ApplicationStopped` doesn't tell of that. .NET 10's host doesn't stop as it is disposed of, and so never signals it;
.NET Framework's web host does stop, but signals it only if it had built its pipeline, which a mapping that throws
prevents. So the applications also stop as the host's service provider disposes of `SystemWebRuntime`, unless they have
stopped already. On .NET 10 the server still runs then: the provider disposes of services in the reverse of the order
it made them in, and `SystemWebRuntime` has it make the server first. So requests that run in ASP.NET finish, and new
ones that reach a mapping get 503.

More than one thread may stop the host. With one in `Run` and another that calls `StopAsync`, `Run` goes on to stop the
host too, and then disposes of it, while the applications may still be stopping for the other. So `SystemWebRuntime`
stops them under a lock, and whoever comes second waits for the first. But with `ApplicationStopped` alone, not every
stop would come there. .NET 10's host signals it once, from whichever `StopAsync` gets to it first, and lets the others
return without waiting for what the signal began. Each of them does wait for the host's services, though. So there a
service of the library's stops the applications, once all services have stopped, the server's included
(`SystemWebLifecycleService`, in its `StoppedAsync`), and `ApplicationStopped` is left for a host that never started,
and for one that a `WebHostBuilder` built. That one calls no `StoppedAsync`, and .NET Framework's web host knows no such
services: the `StopAsync` of either returns at once if another has begun, and the applications stop with the first, on
`ApplicationStopped`, or as `Run` disposes of the host.

## Overlapped recycling

With `SystemWebRecycling.Overlapped` an application runs under `ExternalOverlapped`: an AppDomain that ASP.NET has
decided to unload serves until another has taken over.

**Holding the old one.** ASP.NET ends an AppDomain in two parts. First it waits for changes to settle, and takes the
AppDomain out of ApplicationManager's table, which frees the app ID for another. Then, in a work item, it stops the
registered objects, the `NativeHost` among them, and unloads the AppDomain when they are done. Between the two the
AppDomain works as ever, as nothing that serves a request asks whether a shutdown has begun. So `UnloadHold` takes the
place of the work item, a delegate that HostingEnvironment keeps in a field, and asks the host (`HostLeaving`) whether
the AppDomain is to serve on. If it is, nothing more happens until the host calls `StopHost`, which runs ASP.NET's own
work item. If not, or if asking fails, that runs at once, and this is a recycle like any other:

- for an AppDomain that has nothing to serve: in which ASP.NET could not initialize the application, that goes for its
  `idleTimeout`, or whose `Application_Start` asked for it. ASP.NET runs that once in an AppDomain, so the application
  would never have started in this one. Only the stack that ASP.NET keeps of what began the shutdown tells;
- for one that isn't serving the application;
- if there is an `App_Offline.htm`, which ASP.NET looks for at an AppDomain's first request, so that only a new one
  answers with it (and that only if ASP.NET could initialize the application: it answers with that error first).

Held, the AppDomain differs from before in two things, besides where it gets code it first needs by then (see below):

- **ASP.NET has stopped watching its files**, as when it never recycles (`FileChanges.StopWatching`; see Not recycling).
  It would compile a page that changes again, on the `bin` the AppDomain has loaded, and the new pages of a deployment
  may not go with that. It may have seen the pages change before it is held, as ASP.NET waits for changes to settle, and
  would act on them after that. So `ChangeQueue`, in place of ASP.NET's queue of changes, has none left from the moment
  ASP.NET decides to unload. The AppDomain's static files get the check that goes with files not watched, whose module
  every AppDomain of an overlapped application has from the start, as it can't be added to one that serves.
- **ASP.NET counts it as shutting down**, and it is left at that. So ASP.NET keeps nothing that it compiles from then on
  in Temporary ASP.NET Files, nor does it trim its cache when memory runs low. The application must not count it so:
  many a library ends its background work once `HostingEnvironment.ShutdownReason` has one, for good, and a broken
  deployment can have the AppDomain serve for days. So `UnloadHold` takes the reason away while the AppDomain is held,
  and puts it back when it goes. What looks in the moment before that, or while ASP.NET waits for changes to settle,
  still sees it.

**Keeping the code of the two apart.** An application's AppDomains all have the same files: its `bin`, and what ASP.NET
compiled, in Temporary ASP.NET Files. ASP.NET counts on the last AppDomain having gone when the next starts. Here it
hasn't, and `ApplicationCode` sees to what would go wrong, before the new one is created:

- The old one would find a page it is first asked for in that folder, as the new one compiled it, for its own
  `App_Code`, which would be loaded along with it. So it no longer looks there, and compiles such a page itself. What it
  compiles so it marks for deletion as it goes, and ASP.NET deletes it when the application next starts.
- A page it has in use may have been compiled, before it started, for a control or a master page that nobody has asked
  it for yet. Compiled again, that would be of another type than the one the page casts it to. So it takes all of those
  from the folder first (`BuildResult.VirtualPathDependencies` has them).
- It would load an assembly of `bin` it first needs from the new `bin`. So it loads them as it comes up, as ASP.NET does
  before it compiles a page: all but those that `web.config` removes, and the translations of any, in `bin\de` say.
- The new one's start deletes what is in the folder and not loaded by anyone, such as the translations (`.de.resx`, say)
  that the old one hasn't used yet. So the old one loads them all first.
- If only translations have changed in a folder of resources, ASP.NET compiles them into the files they were in before,
  and what an AppDomain has loaded from a file the runtime gives the next that loads it, whatever is in it by then. So
  right before the new one is created, the old one compares those folders with what ASP.NET noted of them when it
  compiled them, as ASP.NET will. If that would do so, the old one deletes the note. ASP.NET then compiles the folder
  under another name: for an `App_LocalResources` that and the pages it is for, and for `App_GlobalResources`, which
  everything else is compiled with, the whole application (`hash.web`).
- Session state kept outside the process, and view state, may have objects of types from `App_Code`, which name the
  assembly they came from. Where that has gone, as after most recycles, the runtime asks ASP.NET, which gives it the
  present one. Here the old AppDomain has it loaded, so it can't be deleted, and the runtime finds it: the object would
  be of the wrong type. So as the new one takes over it has such a file renamed, as ASP.NET does elsewhere with one it
  can't delete. The old one can't compile any more pages then, and has only its last requests to finish.
- With `compilation`'s `optimizeCompilations`, `App_Code` and the like go by the same names each time too, which nothing
  here can change. So an application that turns it on recycles as under `External`, and the log says so.

**Taking over.** `OverlappedApplication` runs a recycle on a thread of its own. It waits a second, as what changes a
file mostly changes others too, and each change costs the AppDomain that is starting by then. Then it creates an
AppDomain, and has it answer the warm-up requests. They go through `SystemWebMiddleware` as a client's do, but to the
new slot, and the response goes nowhere. They enter the AppDomain by an entry point of their own (`WarmUp` in the host
table), as a status alone doesn't say whether the application works: with `customErrors`, or an `Application_Error` that
clears the error, ASP.NET answers one with a redirect, or with a page that says sorry and a status of 200; and a page
whose master page is missing it answers with 404, as if the page weren't there. So `WarmUpRequest` holds the answer back
until the request has ended, and goes by the errors that ASP.NET had noted in the request's context when the answer was
complete: one that comes up as it goes out, in `Application_PreSendRequestHeaders` say, ASP.NET notes too, but the
client gets its answer. An error that isn't the client's it logs, as nobody would see it otherwise, and answers with a
status of 500 or above. A 404 is the client's if the application throws it, or if it is for what the request asked for,
and not if ASP.NET throws it at the page, for a control the page loads, say: the exceptions tell by where they were
thrown, and by what wraps them. If all come back with less, the new slot is the one that serves from then on, and the
old one gets `StopHost`. Requests in the old AppDomain finish there, and one that reaches it too late is refused, and
goes to the new one, as on any recycle.

**When that fails.** A new AppDomain that can't be created, in which ASP.NET can't initialize the application, or that
answers with an error is unloaded, and the next attempt follows after 5 seconds, the one after that after 10, and so on
up to a minute. Only time brings it about: nothing watches the files by now, as the old AppDomain no longer does, and
the new one has gone. If ASP.NET decides to unload the new one too, for a change made as it started, that is no failure,
and the next attempt follows after a second; but three of those in a row count as one, as the application's start-up may
be what changes the files. The host asks the new AppDomain for that decision (`IsGoing` in the host table) rather than
wait to be asked itself (`HostLeaving`): ASP.NET may wait for more changes in between, for as long as
`waitChangeNotification` says, and what it has by then is half a deployment. Nor does one that is to go have to wait
that out, and keep the app ID meanwhile: `Shutdown` ends the wait, and goes on ending it until ASP.NET has taken the
AppDomain out of the table, or could be waiting no longer (`maxWaitChangeNotification`). A change ASP.NET is being told
of as `Shutdown` runs, the `App_Offline.htm` the host stops it for say, may only then count as the last, and have it wait
as long again, on whichever thread starts the shutdown, the host's own included. An `App_Offline.htm` that turns up ends the recycle, as does stopping the host: the old AppDomain
unloads, and the next request, if there is one, creates another, or gets the one that is being created.

**When it never settles.** The old AppDomain's `Application_End` comes once the new one has taken over, and watches the
files. If it changes one of those, or deletes a folder, ASP.NET is to unload the new one too, whose own
`Application_End` then does the same to the next, without a request in between. On any other recycle the old one is
mostly done before the next starts. So after three AppDomains in a row that served for less than a minute, the next come
as after failed attempts, up to a minute apart, and the log says why that may be.

**When the new one waits for the old.** An application's start-up may wait for what only one AppDomain can have, and the
old one has it for as long as it serves. While the new one warms up, only this application waits, the old one serves,
and the log says so after a minute. But some of the start-up code runs while `CreateObject` creates the AppDomain, its
`PreApplicationStartMethod`s and App_Code's `AppInitialize`, and until that returns the process can create no other
AppDomain, for any application. So `OverlappedApplication` creates on yet another thread, and after 5 minutes lets the
old one go; requests then wait for the new one, as on any other recycle. Those are minutes of its own: while the process
is still at another application's AppDomain, which the old one can't be holding up, it serves on (`HostCreating`).

## Not recycling

With `SystemWebRecycling.Never` an application runs under `ExternalUnwatched`: once its AppDomain is up, and before
its first request, `IgnoreFileChanges` has ASP.NET stop watching its files. ASP.NET has a setting for that,
`<httpRuntime fcnMode="Disabled">`, but it is `web.config`'s: `ApplicationManager` can be given one too, only through
its internal methods, and one in `web.config` wins over it. So `FileChanges` does in the new AppDomain what the setting
would have done from the start, by reflection. It stops `HttpRuntime`'s `FileChangesMonitor`, which waits out a change
it is being told of at that moment, and then sets its mode to disabled: one that is only stopped takes every file it is
asked about later for missing. One thing it puts back where `Stop` took it from, the stopped watcher for deleted
folders: many an `Application_Start` stops that one itself, by reflection, as ASP.NET has no setting for it alone, and
would fail on finding none. Where ASP.NET never made one, as it watched nothing, an idle one goes there.

Until that step ASP.NET watches the files as usual, on purpose. A change while the application starts, a deployment
still under way say, has ASP.NET unload the AppDomain, and the host creates another (see Recycling), where one that came
up half on the old files and half on the new would stay that way for the life of the process. An AppDomain that ASP.NET
has decided to unload by then is left to it: it serves for as long as ASP.NET waits for other changes
(`waitChangeNotification`), and the next one ignores changes.

Nothing then unloads the AppDomain but the application: `HttpRuntime.UnloadAppDomain()`, an `idleTimeout`, or that
ASP.NET can't initialize it, after which ASP.NET unloads it as ever. The next request then creates another, as on a
recycle, which reads the files as they are by then. An application asks for that on purpose, and one that failed to
start has to be able to start once it is fixed, so neither is refused. But ASP.NET's compiler has reasons of its own
that are no change it watches for. The pages of a folder are compiled into one assembly, and one compiled before the
process started is looked at only when a page is first asked for; found changed, the whole folder is compiled anew, the
pages already in use included. The fifteenth time it does that to an assembly in use (`compilation`'s
`numRecompilesBeforeAppRestart`), or the first if the assembly has a WCF service (`.svc`) in use, ASP.NET unloads the
AppDomain. So a deployment that changed a page in each of fifteen folders, or one beside a service, while the process
was stopped, would have had the application end a while after it started. `FileChanges` sets the limit to a number the
count never is, and leaves out the unload for a service.

**Static files** need more. ASP.NET's output cache takes the response of `StaticFileHandler`, for up to a day, and keeps
the file's path and length rather than its bytes, counting on a file change to drop the entry. With nothing watched, a
file that grew goes out cut to its old length, one that shrank ends short of its `Content-Length`, which aborts the
connection, a deleted one is a 500, and one that was empty stays empty. So it goes with any other cached response that
sends a file. The trouble is ASP.NET's own with `fcnMode="Disabled"`; IIS hides it, as it serves static files itself.

So `FileChanges` also adds a module, `UnwatchedFilesModule`; a site that turns file watching off itself gets it too,
whatever its `Recycling`. Before the cache takes a response that sends a file, or nothing at all, the module notes when
the files it sends, and those it says it depends on, were last written to, and how long they are, and gives the response
a validation callback that compares them on every hit: changed, and the cache drops the entry and the file is read anew.
The entry stays otherwise, so a client still gets its 304s. A cache provider other than ASP.NET's own can't store such a
callback, and then the response isn't cached on the server at all.

A validation callback does two things more, which the module undoes. The cache takes any response that has one, and
keeps it for good if it has no expiry: the response of a handler that looks at who asks, and so says nothing of how long
it is good, would go to the next who asks. So the module leaves alone what the cache wouldn't take by itself. And the
cache then no longer heeds a request's `Cache-Control` and `Pragma`, which ask for a fresh response; the callback does,
for a response without another of its own.

The module is added with `HttpApplication.RegisterModuleInternal`, as `web.config` can refuse what the public
`RegisterModule` adds. ASP.NET takes on no more modules once it has processed a request, and the application's start-up
code may have had it process one, to warm up say. So `FileChanges` opens its list again, and has it drop the instance of
the application that request was given, which doesn't have the module. And it gives ASP.NET the module's type under the
alias of its assembly (see The two assemblies), as ASP.NET looks the type up by name for every instance of the
application.

## CET

Since .NET 9, an application's executable is marked compatible with CET hardware shadow stacks, and Windows enforces
them for the whole process. The .NET Framework runtime's exception handling violates them: the first exception it
catches ends the process with `0xC0000409`, a fast-fail in `ntdll`. In practice that happens while creating the ASP.NET
AppDomain.

The flag is in the executable's header and takes effect when the process is created, so no runtime setting can change
it. The package's `Alethic.AspNetCore.SystemWeb.props` sets `CetCompat` to `false` in any application that references
the package, unless the application sets it. `FrameworkRuntime` checks the process's shadow stack policy
(`ProcessUserShadowStackPolicy`, 15) before starting the .NET Framework runtime, and refuses with that advice if shadow
stacks are on.

## Learned the hard way

These come from the spikes that led here.

- **Remoting is slow, and the principal makes it slower.** The first design crossed into the ASP.NET AppDomain by
  remoting. A bare call cost about 6 µs, and a request about 60 µs. During a request, remoting also serialized
  ASP.NET's claims-based `Thread.CurrentPrincipal`, carried in the logical call context, on every call back: 122 µs
  each until it was cleared around the call. Native function pointers cost about 0.7 µs a call and carry nothing
  implicit.
- **A probe sees only its own AppDomain's queue.** .NET Framework's pool keeps a queue for each AppDomain and serves
  them in turn, and the first probe queued in the default AppDomain alone. With two AppDomains, 16 processors and 60
  blocking items in one of them, the default AppDomain's probe waited 995 ms at most, while the blocked AppDomain's own
  probe waited 41 s. A queue waits about a second just for its turn, hence two seconds.
- **`Marshal.GetDelegateForFunctionPointer` returns the original delegate** when the pointer came from
  `GetFunctionPointerForDelegate` in the same runtime, which in a .NET Framework host is always true. The cast to the
  other side's delegate type then fails. Call through C# function pointers instead.
- **`ApplicationManager.CreateObject` with an app ID** hands back an object in the old, dying AppDomain between ASP.NET
  deciding to unload it and taking it out of the manager's table. A new app ID per AppDomain avoided that, at the cost
  of the compiled output and a Temporary ASP.NET Files folder per recycle. Now an application keeps one ID, as under
  IIS. At first the `NativeHost` refused requests as soon as ASP.NET had decided to unload its AppDomain, so with one
  ID every request then waited for the old AppDomain to leave the table: as long as `waitChangeNotification` says, and
  a 503 after 10 seconds. Under IIS the old AppDomain serves until ASP.NET stops it, which it does only once it has
  taken it out of the table, and so it does here. `CreateHost` still looks in the table first, and the host waits for
  an AppDomain still registered to leave.
- **ApplicationManager's table can keep a dying AppDomain.** It records an AppDomain only once
  `HostingEnvironment.Initialize` has run the application's start-up code, and a shutdown that code begins on the same
  thread takes the AppDomain out before that: `CreateObject` then records it, and it stays until it unloads. Asked by its
  app ID meanwhile, the table hands back the dying AppDomain, and ASP.NET answers what reaches it with 503 "Server Too
  Busy". HostingEnvironment's own record, `_removedFromAppManager`, is right, so the library asks the AppDomain itself
  whether it is going, not only the table.
- **An AppDomain can unload before `CreateObject` returns**, which then throws `AppDomainUnloadedException`. ASP.NET
  unloads one whose start-up code asks for a restart, on the thread creating it, a third of a second or so later, by
  when `CreateObject` has usually returned: not if the start-up code goes on after asking, if App_Code and Global.asax
  compile after a `PreApplicationStartMethod` asked, or on a busy machine. The library took that for a failed attempt:
  the request that tried got 500 and the rest 503 for 5 seconds, or at startup, with `StartImmediately`, `MapSystemWeb`
  failed. Now it lets that AppDomain go, and tries again, as after any that began to unload as it was created.
- **An ASP.NET AppDomain looks for assemblies by name only in the GAC, `bin` and its codegen folder**: its
  `PrivateBinPathProbe` keeps out even the application's folder. That is why the library once copied itself into `bin`,
  and why `CreateObject` now creates the AppDomain around an `ISAPIRuntime`, from the GAC. An `ISAPIRuntime` left
  registered turned out harmless outside IIS: ASP.NET stops it, and its `AppDomainRestart` finds nothing to do.
- **`ApplicationManager.CreateObject` with `throwOnError`** throws an application's initialization error after it has
  created the AppDomain but before it records it, so nothing can unload that AppDomain, not even
  `ShutdownApplication`. Without it, ASP.NET records the AppDomain and keeps the error for its requests.
- **`ApplicationManager.CreateObject` is not safe to call concurrently.** It writes the default AppDomain's data store,
  a plain `Dictionary`, and two calls at once corrupt it: every later `CreateObject` in the process then fails with a
  `NullReferenceException`. Tests starting several sites in parallel found it. `ExternalHosting` creates AppDomains one
  at a time.
- **Not watching files is more than not recycling.** ASP.NET's output cache keeps a file's path and length, and reads
  the file when it sends the response: with `fcnMode="Disabled"` it sent changed static files cut to their old length,
  for up to a day (see Not recycling). The first applications here that watched no files did. The first remedy, a
  validation callback on every response that sends a file, had the cache take responses it would have left alone, and
  one visitor could get another's file.
- **The classic pipeline runs `Application_Start` once, even if it throws.** That request gets the error, and the next
  ones an application that started halfway, for as long as its AppDomain lives. IIS's integrated pipeline takes it for a
  failure to initialize, and unloads the AppDomain.
- **On Windows, a connection to a closed loopback port takes about 2 s to be refused**, so a client of `localhost`
  pays 2 s per new connection when the server listens on IPv4 only. That distorted early benchmarks.

- **ASP.NET takes over `ConfigurationManager` in the AppDomain it comes up in.** Hosting an application in a .NET
  Framework host's own AppDomain ("integrated" hosting) was tried, and removed for that. `HostingEnvironment.Initialize`
  always installs ASP.NET's configuration system in `ConfigurationManager` (`HttpConfigurationSystem.EnsureInit`). .NET
  Framework refuses that once anything in the AppDomain has read its configuration, which a host that reads its
  `App.config` at start-up has by then: `ConfigurationManager.SetConfigurationSystem` throws. So the library reset
  `ConfigurationManager`'s private state, by reflection. Keeping ASP.NET's configuration system out was tried too, and
  fails its start-up instead: `HttpRuntime.HostingInit` always calls `HttpConfigurationSystem.CompleteInit`, which
  throws without it. The rest of integrated hosting did what `ApplicationManager` does for an AppDomain it creates,
  through System.Web's and the runtime's internals: the AppDomain's data, the internal `HostingEnvironment.Initialize`,
  ASP.NET's `AppDomainManager` and `BuildManager`'s referenced assemblies; and, as the default AppDomain can't unload,
  it replaced the last step of ASP.NET's shutdown. It had also shown that one AppDomain can't have two sets of
  assemblies: the host's AppDomain at first found what was in the site's `bin` too, by `web.config`'s redirects, and an
  application with some of the host's libraries in other versions got both, and failed far from the cause. Now every
  application runs in an AppDomain that ASP.NET creates for it, as under IIS.
- **HTTP.sys's kernel cache** keeps any response that is `public` and has an `Expires`, if the server lets it, and the
  ASP.NET Core one does by default. ASP.NET gives every static file both, a day ahead, and nothing here takes one out of
  that cache again when it changes or goes: clients get it as it was. Hence the README's `EnableResponseCaching = false`.
- **HTTP.sys ends a request as the last write of its response begins.** A read of the body begun after that fails with
  `ERROR_CONNECTION_INVALID`, even one that would only have found the body's end, and one under way then fails once more
  of the body comes. Either way the server aborts the request, which cancels that write, and the connection is reset in
  the middle of the response. Reading on for the end of a body that ASP.NET had read whole, beside the writing of the
  response, cut large responses short now and then under load: about one in a hundred, with many sent at once. Nor can the library leave what is left of a
  body to HTTP.sys, which reads it by itself only once the last write has begun: a long response, in pieces, to a client
  that sends all of its body before it reads would never get that far.
- **A file at the top of a package's `build` or `buildTransitive` folder is for every framework.** NuGet counts it as an
  asset that any project can use, so it gave the package to a project on .NET 9, or on .NET Framework 4.7.2, without a
  word, and the build then found no library. In a folder for each target framework, the files leave NuGet to refuse a
  project that can use neither, with NU1202. One on .NET 9 or .NET Standard falls back to the .NET Framework files
  with no more than NU1701, so the package's targets stop its build.
- **In the legacy CAS model, an AppDomain in partial trust says it is fully trusted.** Its own grant set is full: the
  policy ASP.NET gives it grants an assembly from outside the application nothing, and only loading one shows it. So
  the library knows partial trust, in either model, by the AppDomain's refusal of it. In full trust, the legacy CAS
  model serves as the other does.
- **ASP.NET keeps .NET Framework's thread pool to 100 threads per processor** as it comes up in an AppDomain, as many as
  `MaxConcurrentThreads` lets into one by default in a 64-bit process. Once pages ran on the thread pool of a .NET
  Framework host, those that block took every thread in a test, and nothing else ran, the server included, until
  something raised the maximum. So the library puts back the maximum the pool had apart from ASP.NET (see On the thread
  pool).
