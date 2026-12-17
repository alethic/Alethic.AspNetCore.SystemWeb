# Architecture

This library serves a classic ASP.NET (System.Web) application from Kestrel, in the same process. System.Web runs only on
.NET Framework, so that is where ASP.NET always runs; what differs between the targets is who else is in the process.

```
 host                                                .NET Framework 4.8 runtime
 (.NET 10, or the same .NET Framework runtime)       ───────────────────────────────────────────
 ──────────────────────────────────────────          default AppDomain: NativeEntry
 Kestrel ─► SystemWebMiddleware                        CreateHost, StopHost
             │ write request into one buffer         ASP.NET AppDomain (one per application, renewed on recycle)
             │ ProcessRequest(ptr, len, id) ───────►   NativeHost.ProcessRequest
             │                                           └► HttpRuntime.ProcessRequest(SystemWebWorkerRequest)
             │   Flush(id, status, headers, body) ◄────── one call per flush; the final flush comes with the end
             │   copy → bounded channel
             └ pump channel → response (async)
```

## The two assemblies

- **`Alethic.AspNetCore.SystemWeb`** (net48 and net10.0) is the host side: `AddSystemWeb`, `MapSystemWeb`, the middleware, and the bridge.
  It depends on Kestrel 2.3 on .NET Framework and on the ASP.NET Core shared framework on .NET 10.
- **`Alethic.AspNetCore.SystemWeb.Shim`** (net48 only) runs inside the .NET Framework runtime: `NativeEntry` in the default AppDomain,
  and `NativeHost` and `SystemWebWorkerRequest` in each ASP.NET AppDomain. It is never referenced. The package carries
  it in a `systemweb` folder, and `buildTransitive/Alethic.AspNetCore.SystemWeb.targets` makes its files `None` items of the application,
  with `CopyToOutputDirectory` and `CopyToPublishDirectory`, so the ordinary build and publish put them in a
  `systemweb` folder beside the application. They go as the library beside them goes, so the two stay one build: the
  build copies them whenever they differ (`IfDifferent`, or `Always` before MSBuild 17.14), and publishing only when
  they are newer, as it does the library, except in a single-file publish, which bundles the library afresh each time.
  `ExcludeFromSingleFile` keeps them beside the executable in a .NET single-file publish. The default AppDomain loads it
  from there; the host side looks beside the executable too, since an application that extracts itself
  (`IncludeAllContentForSelfExtract`) runs from another folder.
  At startup the host side checks it is the same version as itself, and copies it into the application's `bin` folder, the
  only place an ASP.NET AppDomain loads application assemblies from, with its `.pdb` if `bin` will take it; before each
  later AppDomain it puts the same bytes back if they have gone or changed. Identical files are left alone, so a `bin`
  the host may not write serves if both are in it already. It depends on nothing but the framework, so that copy brings
  no other assemblies into the application's `bin`.
- **Both are strong-named**, like every assembly in the repository, with the checked-in `Alethic.AspNetCore.SystemWeb.snk`. An ASP.NET
  AppDomain loads `Alethic.AspNetCore.SystemWeb.Shim` by its full identity, and the default AppDomain's `AssemblyResolve` handler
  answers only for the same name, version and public key token, so two versions of the library in one process each keep
  their own.

## Starting

`MapSystemWeb` refuses what it can before anything starts, as the .NET Framework runtime, once started, stays for the
life of the process: a folder not given or not there, and a mapping that no request could reach. ASP.NET Core tries
mappings in order, and each takes every request under its path, so a mapping under one made before it on the same
pipeline, or on a branch made after `/` was mapped, would never get one. The paths are kept among the pipeline's
properties, which a branch reads as its parent's until it sets its own, marked with the pipeline they belong to. A
branch's paths may lie below its parent's, as under `Map`, so of its parent's only `/` counts, and branches by host
name, say, can each map `/`. Under `MapWhen` and `UseWhen` a branch's paths are its parent's, but a branch can't tell
which it is under: one that maps a path its parent mapped before it goes unnoticed, as does a `Map` branch under such a
path, though the parent's mapping takes all their requests.

`HostBridge.EnsureStarted` runs once per process. It allocates the bridge table (`Interop/NativeBridgeTable.cs`) in
native memory and puts the host's callbacks in it. Then it calls `NativeEntry.Bootstrap` with the table's address:

- **On .NET 10**, through the .NET Framework's hosting API: `CLRCreateInstance`, then `ICLRMetaHost::GetRuntime`,
  `ICLRRuntimeInfo::GetInterface(ICLRRuntimeHost)`, `ICLRRuntimeHost::Start` and `ExecuteInDefaultAppDomain`, all
  through their COM vtables directly.
- **On .NET Framework**, by loading the assembly into the host's own default AppDomain and calling it.

`Bootstrap` puts two entry points in the table, `CreateHost` and `StopHost`. `CreateHost` creates an ASP.NET AppDomain
with `ApplicationManager.CreateObject`. Each AppDomain gets a new app ID, so a new one can start while an old one for
the same application drains. Its `NativeHost` then publishes `ProcessRequest` and `Release`. Those are function
pointers made from delegates created *in that AppDomain*, and in .NET Framework such a pointer belongs to its
delegate's AppDomain, so calling it lands straight inside ASP.NET's AppDomain. The `NativeHost` takes no remoting
lease, so remoting holds it, and those delegates with it, until the AppDomain unloads.

Only once the `NativeHost` has the host's callbacks does it register with ASP.NET. ASP.NET stops every registered
object as soon as it starts to unload an AppDomain, and a `Stop` that called the host through a callback not yet set
would end the process. If ASP.NET started to unload the AppDomain while it was being created, a deployment's change
to `bin` say, its pass over the registered objects may have come too early to find the `NativeHost`, and would then
wait out its `shutdownTimeout`; so a `NativeHost` that finds `ShutdownReason` set as it registers stops at once.

## A request

- **Handing over.** The middleware reads the body and writes the request into one pooled buffer (the format is in
  `RequestWriter`). It calls `ProcessRequest` with a pointer to the buffer and an ID, a GC handle to the request's state.
  A body that came without a length, chunked over HTTP/1.1 or with no `Content-Length` over HTTP/2 or HTTP/3, which
  have no chunked coding, goes to ASP.NET with a `Content-Length`, in place of any `Transfer-Encoding`.
- **Inside ASP.NET.** The .NET Framework side copies the request out and runs `HttpRuntime.ProcessRequest` with a
  `SystemWebWorkerRequest`. The worker request buffers the response and calls the host's `Flush` once per flush, with
  pointers into pinned arrays. The final flush is held back and sent with the end of the request, so a buffered
  response costs one call back.
- **Back in the host.** The host copies each flush into pooled buffers and queues it on a bounded channel. The
  middleware drains the channel into the response asynchronously, on another thread, so ASP.NET running the request
  synchronously on the middleware's own thread can't deadlock against it.

The library supplies what IIS would otherwise:

- `Content-Length`, which ASP.NET reports through `SendCalculatedContentLength`, a method the base class ignores.
- A canonical path, as HTTP.sys makes one. Kestrel decodes `%5C` to a backslash and resolves dot segments only
  between slashes, so the middleware turns backslashes into slashes, drops empty and `.` segments and resolves `..`,
  refusing with 400 a path that would climb above the application. HTTP.sys does this before IIS picks an
  application or applies a rule, but ASP.NET Core has routed the request by then, `Map` and any middleware before
  `MapSystemWeb` alike, on the path as Kestrel decoded it: `Map("/legacy")` takes neither `/legacy%5CDefault.aspx` nor
  `//legacy/Default.aspx`, and `/` would get them. So a request whose path is not canonical is not served: it is
  redirected to the canonical path, with 301 for `GET` and `HEAD` and 308, which keeps the method and the body, for
  any other, and the request that follows is routed on the path ASP.NET gets. Only a hidden segment's 404 and a
  folder's redirect with a slash come first. ASP.NET only ever gets a canonical path; the raw URL stays as sent.
- Default documents.
- A redirect from a folder's URL to the same URL with a trailing slash, the application's own URL included.
- Hiding `bin` and the other special folders, which the classic pipeline would otherwise serve. The segments of the
  canonical path are compared as Windows reads them, so `bin.` and `bin::$INDEX_ALLOCATION` are hidden too.
- The split of path info, which IIS makes at its handler mappings: at the first dotted segment that is an existing
  file, or is no folder and matches a handler's path in `<httpHandlers>`, whether or not a file is there. The handlers
  are those that apply at that segment, ASP.NET's own `*.svc` and `*_AppService.axd` among them, so ELMAH's
  `/elmah.axd/stylesheet` reaches ELMAH with the path info `/stylesheet`.
- An IPv4 client's address, and the server's own, in IPv4 form, as IIS reports them. For `*`, `+` or a host name other
  than `localhost`, Kestrel listens on a dual-mode socket, which sees an IPv4 client as `::ffff:10.0.0.5`; ASP.NET gets
  `10.0.0.5`.

Default documents and the folder redirect look only inside the application's folder. A path that names nothing there,
one with a `:` say, goes to ASP.NET as it is, and ASP.NET answers it.

On an early `Response.Flush()` over HTTP/1.1, ASP.NET adds `Transfer-Encoding: chunked` and frames the chunks itself.
Kestrel passes app-framed chunks through untouched. ASP.NET adds the header whatever the method, though, and Kestrel
refuses it on a response that cannot have a body: one to `HEAD`, or a 1xx, 204, 205 or 304. Such a response goes out
without ASP.NET's `Transfer-Encoding` and without its body, which for `HEAD` is only that framing. `HEAD` and 304 keep
ASP.NET's `Content-Length`, the length a GET would have; a 205 says 0, and 1xx and 204 have none.

Over HTTP/2 and HTTP/3, ASP.NET adds no `Transfer-Encoding` and frames nothing, as it checks for HTTP/1.1, so a flushed
response goes out in the protocol's own frames.

`Response.Close()` takes effect after the flushes before it, which may still be on their way to the client: the host
queues the close behind them, and tells ASP.NET from then on that the client has gone. If nothing has gone out, the
connection is aborted, as IIS resets it. Otherwise the response ends in order, as Kestrel's abort would drop what is
still on its way; the host has read the whole request body, so the connection is still in step. Where ASP.NET framed
the chunks itself, the host adds the last chunk, which ASP.NET leaves out after a close. Over HTTP/1.x, Kestrel 10 then
closes the connection; Kestrel 2.3 can't once the head has gone out, and keeps it. ASP.NET takes this path itself for a
request body over `maxRequestLength`: it flushes its error page, then closes the connection.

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

If writing the response fails in any other way, the client gets a 500 if nothing has gone out yet, and an aborted
connection if something has: never what looks like a whole response.

A flush the host cannot take, out of memory say, aborts the connection, rather than the response going on without it.
If the .NET Framework side cannot hand over the end of a response, it reports the response as failed instead, and the
host aborts the connection too. Either way the request ends, rather than waiting for an end that never comes.

## Recycling

ASP.NET unloads an AppDomain when `web.config`, `bin` or `App_Code` change. Calling a function pointer into an
AppDomain that has unloaded would end the process, so `HostSlot` counts the calls into each AppDomain that are under way:

- **When ASP.NET starts unloading**, `NativeHost.Stop` calls the host's `HostStopping`. The slot is retired, so no new
  call starts, and the host returns how many calls are still running. A `Release` already on its way, from the last
  call out of a slot that a refused request retired first, counts as one.
- **Releasing the AppDomain.** If no calls are running, the AppDomain unregisters at once; otherwise the last call to
  return calls `Release`.
- **Refused requests.** A request that reaches an AppDomain whose `ShutdownReason` is already set is refused. That
  retires the slot from the host's side, and the request is retried on a new AppDomain.
- **Unloaded.** `HostUnloaded` arrives from the AppDomain's `DomainUnload` event.

The application's next request creates a fresh AppDomain, whatever `StartImmediately` says. Requests during a recycle
don't fail (the tests send 250, in five bursts of 50 concurrent requests), and a request already running in the old
AppDomain finishes there.

Before it creates an AppDomain, the library puts `Alethic.AspNetCore.SystemWeb.Shim.dll` back in `bin` if it is missing
or differs, as after a deployment that mirrors its build output into `bin`. The AppDomain before has gone or is going
by then, so the write recycles nothing that serves requests.

Creating an AppDomain can still fail:

- **ASP.NET cannot initialize the application**: `App_Code` doesn't compile, a start-up method throws, a setting is
  refused. `CreateObject` is called without `throwOnError`, so the AppDomain stays: ASP.NET answers its requests with
  the error and unloads it itself, as under IIS. At startup, with `StartImmediately`, the library unloads it at once
  and `MapSystemWeb` fails instead.
- **The AppDomain cannot load the library**: `web.config` does not parse, and ASP.NET stops before it adds `bin` to
  the AppDomain's probing path; or `bin` lacks the library and can't be written. `CreateHost` shuts that AppDomain
  down and fails, and the request that tried gets 500. For the next 5 seconds the application's requests get 503,
  rather than each starting another attempt. At startup, with `StartImmediately`, `MapSystemWeb` fails instead.

When the host stops, after the server has stopped taking requests, each application's AppDomain is unloaded
(`StopHost`), and the host waits for `HostUnloaded`. `ShutdownTimeout` bounds the whole stop, the wait for an
AppDomain still being created included; that AppDomain is unloaded as soon as it exists.

## CET

Since .NET 9, an application's executable is marked compatible with CET hardware shadow stacks, and Windows enforces
them for the whole process. The .NET Framework runtime's exception handling violates them: the first exception it
catches ends the process with `0xC0000409`, a fast-fail in `ntdll`. In practice that happens while creating the ASP.NET
AppDomain.

The flag is in the executable's header and takes effect when the process is created, so no runtime setting can change
it. `buildTransitive/Alethic.AspNetCore.SystemWeb.props` sets `CetCompat` to `false` in any application that references the package, unless
the application sets it. `FrameworkRuntime` checks the process's shadow stack policy (`ProcessUserShadowStackPolicy`,
15) before starting the .NET Framework runtime, and refuses with that advice if shadow stacks are on.

## Learned the hard way

These come from the spikes that led here.

- **Remoting is slow, and the principal makes it slower.** The first design crossed into the ASP.NET AppDomain by
  remoting. A bare call cost about 6 µs, and a request about 60 µs. During a request, remoting also serialized
  ASP.NET's claims-based `Thread.CurrentPrincipal`, carried in the logical call context, on every call back: 122 µs
  each until it was cleared around the call. Native function pointers cost about 0.7 µs a call and carry nothing
  implicit.
- **`Marshal.GetDelegateForFunctionPointer` returns the original delegate** when the pointer came from
  `GetFunctionPointerForDelegate` in the same runtime, which in a .NET Framework host is always true. The cast to the
  other side's delegate type then fails. Call through C# function pointers instead.
- **`ApplicationManager.CreateObject` with an app ID** hands back the old, dying AppDomain's object between ASP.NET
  deciding to unload and telling the manager. Hence a new app ID per AppDomain.
- **`ApplicationManager.CreateObject` with `throwOnError`** throws an application's initialization error after it has
  created the AppDomain but before it records it, so nothing can unload that AppDomain, not even
  `ShutdownApplication`. Without it, ASP.NET records the AppDomain and keeps the error for its requests.
- **`ApplicationManager.CreateObject` is not safe to call concurrently.** It writes the default AppDomain's data store,
  a plain `Dictionary`, and two calls at once corrupt it: every later `CreateObject` in the process then fails with a
  `NullReferenceException`. Tests starting several sites in parallel found it. `NativeEntry` creates AppDomains one at
  a time.
- **On Windows, a connection to a closed loopback port takes about 2 s to be refused**, so a client of `localhost`
  pays 2 s per new connection when the server listens on IPv4 only. That distorted early benchmarks.

## Not done yet

- **Streaming.** Request bodies are read whole before ASP.NET sees them, and a file response is held in memory until
  the next flush.
- **Forced unloads.** If ASP.NET gives up waiting (`shutdownTimeout`) and unloads an AppDomain with a call still
  inside it, .NET Framework aborts that thread, and the abort would reach the native boundary.
- **Threads.** ASP.NET runs the synchronous part of a request on the server's thread-pool thread, as under ISAPI.
- **HTTPS** is untested. Kestrel on .NET 10 negotiates HTTP/2 over TLS; the tests speak HTTP/2 to it without TLS, and
  HTTP/3 not at all. Kestrel 2.3, on .NET Framework, speaks only HTTP/1.x.
- **Unsupported:** Windows authentication, client certificates, and most server variables.
