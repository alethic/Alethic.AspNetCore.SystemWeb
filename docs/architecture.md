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
  `systemweb` folder beside the application. `ExcludeFromSingleFile` keeps them beside the executable in a .NET
  single-file publish. The default AppDomain loads it from there.
  At startup the host side checks it is the same version as itself, and copies it into the application's `bin` folder, the
  only place an ASP.NET AppDomain loads application assemblies from. It depends on nothing but the framework, so that
  copy brings no other assemblies into the application's `bin`.
- **Both are strong-named**, like every assembly in the repository, with the checked-in `Alethic.AspNetCore.SystemWeb.snk`. An ASP.NET
  AppDomain loads `Alethic.AspNetCore.SystemWeb.Shim` by its full identity, and the default AppDomain's `AssemblyResolve` handler
  answers only for the same name, version and public key token, so two versions of the library in one process each keep
  their own.

## Starting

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
delegate's AppDomain, so calling it lands straight inside ASP.NET's AppDomain.

## A request

- **Handing over.** The middleware reads the body and writes the request into one pooled buffer (the format is in
  `RequestWriter`). It calls `ProcessRequest` with a pointer to the buffer and an ID, a GC handle to the request's state.
- **Inside ASP.NET.** The .NET Framework side copies the request out and runs `HttpRuntime.ProcessRequest` with a
  `SystemWebWorkerRequest`. The worker request buffers the response and calls the host's `Flush` once per flush, with
  pointers into pinned arrays. The final flush is held back and sent with the end of the request, so a buffered
  response costs one call back.
- **Back in the host.** The host copies each flush into pooled buffers and queues it on a bounded channel. The
  middleware drains the channel into the response asynchronously, on another thread, so ASP.NET running the request
  synchronously on the middleware's own thread can't deadlock against it.

The library supplies what IIS would otherwise:

- `Content-Length`, which ASP.NET reports through `SendCalculatedContentLength`, a method the base class ignores.
- Default documents.
- A redirect from a folder's URL to the same URL with a trailing slash.
- Hiding `bin` and the other special folders, which the classic pipeline would otherwise serve.
- The split of path info at the first dotted segment that is an existing file.

On an early `Response.Flush()` over HTTP/1.1, ASP.NET adds `Transfer-Encoding: chunked` and frames the chunks itself.
Kestrel passes app-framed chunks through untouched.

## Recycling

ASP.NET unloads an AppDomain when `web.config`, `bin` or `App_Code` change. Calling a function pointer into an
AppDomain that has unloaded would end the process, so `HostSlot` counts the calls into each AppDomain that are under way:

- **When ASP.NET starts unloading**, `NativeHost.Stop` calls the host's `HostStopping`. The slot is retired, so no new
  call starts, and the host returns how many calls are still running.
- **Releasing the AppDomain.** If no calls are running, the AppDomain unregisters at once; otherwise the last call to
  return calls `Release`.
- **Refused requests.** A request that reaches an AppDomain whose `ShutdownReason` is already set is refused. That
  retires the slot from the host's side, and the request is retried on a new AppDomain.
- **Unloaded.** `HostUnloaded` arrives from the AppDomain's `DomainUnload` event.

The application's next request creates a fresh AppDomain. Requests during a recycle, including 250 concurrent ones in
the tests, don't fail, and a request already running in the old AppDomain finishes there.

When the host stops, after the server has stopped taking requests, each application's AppDomain is unloaded
(`StopHost`), and the host waits for `HostUnloaded`.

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
- **HTTP/2.** Kestrel on .NET 10 negotiates HTTP/2 over TLS, and ASP.NET's own chunk framing would then be wrong.
  HTTPS is untested.
- **Unsupported:** Windows authentication, client certificates, and most server variables.
