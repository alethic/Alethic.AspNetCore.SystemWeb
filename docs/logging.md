# Logging

The library logs through the host's own logging, under four categories whose names all begin with
`Alethic.AspNetCore.SystemWeb`. On .NET 10 its messages show wherever the host's own do. A .NET Framework host has to add
a log provider first.

| Category | What it logs | Event IDs |
| --- | --- | --- |
| `Alethic.AspNetCore.SystemWeb.Applications` | applications and their AppDomains: starting, recycling, unloading and stopping | 101 to 136 |
| `Alethic.AspNetCore.SystemWeb.Requests` | single requests: handing them to ASP.NET, reading their bodies, writing ASP.NET's responses, and the errors ASP.NET answers them with | 201 to 221 |
| `Alethic.AspNetCore.SystemWeb.Threads` | the threads that run ASP.NET's requests, and the host's thread pool | 301 to 310 |
| `Alethic.AspNetCore.SystemWeb.Shim` | the .NET Framework side, the library's part inside ASP.NET | 401 to 452 |

The first three are the host side's.

## Categories

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Warning",
      "Alethic.AspNetCore.SystemWeb": "Information"
    }
  }
}
```

With this `appsettings.json`, a .NET 10 host logs every other category from Warning up, and all of the library's from
Information up. One rule covers them all, as ASP.NET Core applies a rule for a category to every category whose name
begins with it. Without a `Logging` section, `WebApplication` logs every category from Information up, the library's
included. It reads `appsettings.json` from its content root, which is the current directory unless the host sets
another.

Keep the library at Information. Its Information messages are few: they say when an application starts, when an
AppDomain comes and goes, and why.

To quiet the .NET Framework side alone, give it a rule of its own:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Warning",
      "Alethic.AspNetCore.SystemWeb": "Information",
      "Alethic.AspNetCore.SystemWeb.Shim": "Warning"
    }
  }
}
```

That hides its `ready`, `up for`, `is to unload` and `unloading` lines, which say when AppDomains come and go, and give
ASP.NET's reason for every recycle. It also hides its line for an AppDomain that began to unload as it was created, its
lines on the .NET Framework thread pool's limits, and the lines that follow its Warnings about that pool, which say how
long what waited took to run in the end.

To follow single requests, set `Alethic.AspNetCore.SystemWeb.Requests` to Debug. Its Debug lines come with requests
that fail in ways a client causes, or another line already reports: [Debug](#debug) lists them.

## Seeing the log on .NET Framework

```csharp
// .NET Framework 4.8
using System;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

static class Program
{
    static void Main()
    {
        var site = Path.Combine(AppContext.BaseDirectory, "site");

        new WebHostBuilder()
            .UseKestrel()
            .UseUrls("http://localhost:5000")
            .ConfigureLogging(logging => logging
                .AddConsole()
                .SetMinimumLevel(LogLevel.Warning)
                .AddFilter("Alethic.AspNetCore.SystemWeb", LogLevel.Information))
            .ConfigureServices(services => services.AddSystemWeb())
            .Configure(app => app.MapSystemWeb("/", site))
            .Build()
            .Run();
    }
}
```

This is [getting-started's host](getting-started.md#a-net-framework-48-host), with the filters of the
`appsettings.json` above.

- **A `WebHostBuilder` has no log provider of its own.** Without one, nothing the library logs is seen, and the
  messages that end `The log has the details.` point at nothing. `AddConsole` comes from the
  `Microsoft.Extensions.Logging.Console` package, version 8.0.1, which getting-started's project file references. That
  version keeps the Microsoft.Extensions packages at the versions the library's package brings.
- **`SetMinimumLevel(LogLevel.Warning)`** sets every other category to Warning. Without it, every category logs from
  Information up, and the filter for the library changes nothing.

## The .NET Framework side's messages

- **Event IDs and text.** Each line has an event ID of its own, from 401 to 452, and arrives as one value, `{Message}`,
  its placeholders filled in already: that is why they are lowercase below. A line about an application has that
  application's `{VirtualPath}`, `{PhysicalPath}` and `{AppId}` too, and the host's `{Token}` for the AppDomain it is
  about, as the host side's lines have them; a line about no application, `ready` say, has none of them.
- **An exception as the entry's exception.** A line that reports an exception ends at its full stop, and carries the
  exception as the log entry's. Its type is the library's own, and its `ToString()` gives the .NET Framework side's
  exception as it was, with its type, message, stack and inner exceptions, which is what a console or a file shows.
- **Levels:** Debug, Information, Warning or Error.
- **AppDomains by name and host token.** A line about an ASP.NET AppDomain names it by ASP.NET's own name for it,
  `HttpRuntime.AppDomainId`, and the host's token for it, `(host {token})`, which the host side's lines about the same
  AppDomain give as `(host {Token})`.
- **Standard error, before the log.** As it starts, until it can reach the host's log, the .NET Framework side writes to
  standard error. So if it fails to start, its error, `Bootstrap failed.` and the reason, may be on standard error
  rather than in the log.
- **More than one host in a process.** A line about an application goes to the log of the host that maps or registered
  it, and so does a line about what an ASP.NET AppDomain of it queues to the .NET Framework thread pool (451, 452), as
  other lines about an AppDomain do. A line about no application, about the process, the .NET Framework thread pool as a
  whole or what the host queues to it say (418, 419), goes to the log of the host that last started an application; once
  that host stops, to the one started before it that still runs. So does a line about an AppDomain that its host has let
  go of, as it has unloaded, and the host side's `ASP.NET's {Callback} callback failed for a request the host could not
  find.`, which can't be tied to a host. Every other host-side message goes to the log of the host it concerns.

The host side's messages are structured, with named values such as `{VirtualPath}`, `{PhysicalPath}`, `{AppId}`,
`{Token}` and `{Path}`, which a structured log keeps as properties, and each has an event ID of its own. `{Path}` is all
of a request's path, with the path of the branch that maps the application.

Four of its lines about a request, 207 to 210, are logged on a thread that ASP.NET Core's scope for the request doesn't
reach. They carry a scope of their own, with the request's `RequestId` and `RequestPath` as ASP.NET Core's lines about the
request have them, so that a provider that includes scopes ties them to the request.

## The messages, by when they appear

These are all the messages from Information up, on both sides, grouped by when they come. Each gives its level, its
side, its event ID, its text with the placeholders a log fills in, and what it means. `{PhysicalPath}` always ends in a
backslash. A message that can come again and again says how often it is logged at most.

### As the host starts, and as an AppDomain comes up

- **Information**, .NET Framework side (401): `.NET Framework {version} ready in the default AppDomain, from {path}`.
  The .NET Framework side has started, once per process. `{path}` is the `Alethic.AspNetCore.SystemWeb.Shim.dll` in the
  `systemweb` folder.
- **Error**, .NET Framework side (402): `Bootstrap failed.` The .NET Framework side could not start. It may be on
  standard error rather than in the log. The mapping then fails with `Starting the System.Web bridge failed: 0x{hr}.`
  See [troubleshooting](troubleshooting.md#the-host-doesnt-start).
- **Information**, host side (101): `{VirtualPath} at {PhysicalPath} is ASP.NET application {AppId}.` A mapping has
  given the application its app ID. See [starting and stopping](starting-and-stopping.md#app-ids).
- **Information**, .NET Framework side (403): `ASP.NET AppDomain {id} up for {vpath} (host {token})`, ending `; it
  ignores changes to its files` under `Never`. ASP.NET has created an AppDomain for the application.
- **Information**, .NET Framework side (404): `The .NET Framework thread pool starts {min} worker threads and {minIo}
  for I/O without delay, and has at most {max} and {maxIo}, as it stands once ASP.NET has come up for {vp} at {pp}.`
  Once per process, for the first AppDomain; at Debug for the others. See
  [threads](threads.md#the-net-framework-thread-pool).
- **Information**, .NET Framework side (405): `ASP.NET lowered how many threads the .NET Framework thread pool starts
  without delay to {to} as it came up for {vp} at {pp}; it is back at {min} worker threads and {minIo} for I/O.` ASP.NET
  sets the pool's minimum as it creates an AppDomain, and the library has put back the higher one an application or the
  host had set.
- **Information**, .NET Framework side (450): `As ASP.NET came up for {vp} at {pp}, the .NET Framework thread pool's
  maximum went down to {most} worker threads; it may have {max} again, as an application's requests run on the pool.`
  ASP.NET sets the pool's maximum to 100 per processor as it creates an AppDomain, and the library has put back the
  higher one the pool had apart from ASP.NET. It does so on a .NET Framework host, once an application of the process
  runs with `ThreadPool`, for as long as the process runs. A maximum that anything else sets while ASP.NET comes up, in
  any AppDomain, counts as ASP.NET's: one that an application's `PreApplicationStartMethod` or `AppInitialize` sets,
  say. See [threads](threads.md#the-thread-pools-maximum-on-net-framework).
- **Information**, host side (102): `ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) created in
  {Elapsed} ms.` The AppDomain serves from now on. It follows the `up for` line.
- **Information**, host side (305): `The ASP.NET application for {VirtualPath} at {PhysicalPath} runs its requests on
  dedicated threads, {Count} at most at once in an AppDomain.` With `Dedicated`, once per application, right after the
  line above for the first of its AppDomains that ASP.NET initializes. `{Count}` is its `MaxConcurrentThreads`. See
  [threads](threads.md#where-application-code-runs).
- **Information**, host side (306): `The ASP.NET application for {VirtualPath} at {PhysicalPath} runs its requests on
  {Pool}, {Count} at most at once in an AppDomain. The pool starts {MinThreads} worker threads without delay and has
  {MaxThreads} at most, with {Processors} processors to run them on; a page that blocks holds one. The application asks
  for {MinPoolThreads} with MinPoolThreads, and the most that an application of the process asks for is
  {MostMinPoolThreads}.` In place of the line above, with `ThreadPool`. `{Pool}` is `.NET 10's thread pool` on .NET 10,
  and `the .NET Framework thread pool` on .NET Framework; `{MinThreads}` and `{MaxThreads}` are that pool's, as they
  stand then: on a .NET Framework host, ASP.NET's of the moment, one and 100 per processor, should another AppDomain be
  coming up just then. `{Processors}` is how many processors the process may run on, as `MaxConcurrentThreads`' default
  counts them. See [threads](threads.md#threadpool).
- **Warning**, host side (307): `.NET 10's thread pool starts {Kept} worker threads without delay, not the {Asked} that
  the ASP.NET application for {VirtualPath} at {PhysicalPath} asks for with MinPoolThreads, and has {MaxThreads} at
  most: {Reason}. Should more pages block than that, what is queued to the pool waits, and the server's own work with
  it: for the pool to add threads, one or two a second at best, or, once it has as many as it may have, for one of them
  to come free.` On a .NET 10 host, as such an application is mapped. `{Reason}` says why, as far as what the pool has
  tells: the process runs on the Windows thread pool, which has no minimum; the pool starts as many threads as it may
  have, and refuses a minimum above its maximum, which the library leaves as the host has it; or a minimum forced on the
  pool keeps it lower, whatever the maximum. On a .NET Framework host, 422 says the same. See
  [threads](threads.md#the-thread-pools-minimum).
- **Warning**, .NET Framework side (406): `The application in AppDomain {id} recycles as with OnChange, not Overlapped:
  its web.config turns on compilation's optimizeCompilations, with which a new AppDomain would get the code of the one
  still serving.` See [recycling](recycling.md#overlapped).
- **Warning**, .NET Framework side (407): `ASP.NET may unload AppDomain {id} (host {token}) before a request has left it
  that takes longer than its shutdownTimeout.` Such a request still ends, as ASP.NET waits for it, but the AppDomain may
  then unload before the request is out of it, and that ends the host's process. This is untested. See
  [`hostingEnvironment`](web-config.md#hostingenvironment).
- **Warning**, .NET Framework side (408): `Whether ASP.NET has begun to unload AppDomain {id} (host {token}) could not
  be read; only ApplicationManager's table tells.`

### When an application can't be created or initialized

[Starting and stopping](starting-and-stopping.md#a-broken-application-after-start) has what clients get meanwhile.

- **Error**, .NET Framework side (412): `ASP.NET could not initialize the application in AppDomain {id} (host {token}).`
  Its exception is ASP.NET's own error: a compile error in `App_Code`, say, or a `web.config` that doesn't parse.
- **Error**, .NET Framework side (413): `Creating the ASP.NET AppDomain for {vp} at {pp} failed.` Its exception is the
  reason: ASP.NET's own, or an application value that the new AppDomain couldn't take, whose exception says `The
  application value "{name}" couldn't be deserialized in ASP.NET's AppDomain: {reason}` or `The application value
  "{name}" can't be given: the AppDomain has data of that name already, …`. See
  [values from the host](values.md#when-a-value-cant-cross).
- **Error**, .NET Framework side (449): `The ASP.NET AppDomain for {vp} at {pp} (host {token}) is in partial trust,
  which isn't supported: it refuses the library.` Its exception is the refusal: a `SecurityException`, or, in the legacy
  CAS model, a `FileLoadException` from a `PolicyException`. The host's Error that follows, 104 or 105, has a
  `NotSupportedException` that says the same. See [web.config settings](web-config.md#trust).
- **Error**, host side (104): `Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed.` as the host
  starts, or (105) `Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed; requests get 503 for the
  next {Seconds} s.` after it has.
- **Warning**, host side (106): `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and
  answers its requests with the error until it unloads the AppDomain, which it does after the first; then requests get
  503 until {Seconds} s after this attempt, rather than each creating another AppDomain.`, or, where ASP.NET keeps the
  AppDomain, (107) `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its
  requests with the error until it unloads the AppDomain.`
- **Warning**, host side (108): `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} began to unload as it was
  created {Count} times in a row, so requests get 503 for the next {Seconds} s. Does the application's start-up change
  its bin, App_Code, App_Browsers or web.config, or unload its AppDomain?` As the host starts, it is the Error 104
  instead, whose exception says so.
- **Information**, .NET Framework side (415): `The ASP.NET AppDomain for {vp} at {pp} began to unload while it was
  created, and was let go.` It began to unload as it came up, after a change to the application's files, say, or as
  its start-up code asked. Another attempt follows. If it unloaded before ASP.NET had initialized it, ASP.NET also
  reports it in the Windows Application event log, as the Error 1325 `Failed to initialize the AppDomain`, with an
  `AppDomainUnloadedException`.
- **Information**, host side (109): `The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still
  registered under app ID {AppId}; waiting up to {Seconds} s for it to go.`
- **Warning**, host side (110): `The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} was still registered
  under app ID {AppId} after {Seconds} s, so no new one was created; requests get 503 until it goes.` A host that is
  starting then goes on without one.
- **Warning**, .NET Framework side (416): `Unregistering the ISAPIRuntime of the ASP.NET AppDomain for {vp} at {pp}
  (host {token}) failed.` Not for an AppDomain that has unloaded meanwhile, which is nothing to report.
- **Error**, .NET Framework side (417): `The ASP.NET AppDomain for {vp} at {pp} (host {token}) failed to start, and
  starting to unload it failed too.`

### While requests are served

- **Warning**, host side (301): `Requests to the ASP.NET application for {VirtualPath} at {PhysicalPath} wait, as it
  has all {Count} threads it may have at once: see MaxConcurrentThreads. Do its pages wait for something that doesn't
  come?` At most once a minute. See [threads](threads.md#maxconcurrentthreads).
- **Warning**, host side (302): `Requests to the ASP.NET application for {VirtualPath} at {PhysicalPath} get 503, as
  {Count} wait for a thread already, as many as its appRequestQueueLimit lets wait. Do its pages wait for something
  that doesn't come?` At most once a minute. See [threads](threads.md#the-wait-queue).
- **Error**, host side (303): `No thread could be started to start the ASP.NET application for {VirtualPath} at
  {PhysicalPath} on, so requests that find no AppDomain of it are answered with 500: {Count} since the last of these
  lines.` At most once a minute. The process is out of memory for threads, most likely.
- **Error**, host side (219): `The ASP.NET application for {VirtualPath} at {PhysicalPath} failed on {Method} {Path},
  and answered {Status}: {Count} since the last of these lines.` At most once a minute for each application. Its
  exception is the error ASP.NET answered the request with, as the application left it after its `Application_Error`:
  what a page threw, say, or `Request timed out.` for `executionTimeout`. `{Status}` is the status the response went out
  with. Not for an error the application cleared with `Server.ClearError()`. One that says the request was at fault, a
  page that isn't there say, and one whose client had gone come at [Debug](#debug) instead. ASP.NET's own error pages
  and health monitoring report the error too, as under IIS.
- **Warning**, host side (308): `What is queued to .NET 10's thread pool has waited over a second for a thread: it has
  {Threads} threads, which are busy, and {Pending} work items wait. ...`, which goes on to give the pool's limits, how
  many calls into ASP.NET run now, `{Calls}`, whichever application's, and what to do: raise `MinPoolThreads`. On a
  .NET 10 host, once an application with `ThreadPool` has been mapped, in the log of the host that started last; at most
  once a minute, ending `It waited so {Untold} more times since the last of these lines.` Then, at Information (309):
  `What was queued to .NET 10's thread pool ran after {Seconds} s.` See [threads](threads.md#the-thread-pools-minimum).
- **Warning**, host side (310): `Nothing watches whether .NET 10's thread pool runs what is queued to it without
  delay.` Once per process: the Warning above can't come.
- **Warning**, .NET Framework side (418): `What the host queues to the .NET Framework thread pool has waited over two
  seconds for a thread: ...`, which goes on to say how many of the pool's threads are busy and its limits; what waits
  meanwhile, the server's own work and, once an application's requests run on the pool, the pages of the applications on
  it; how many calls into ASP.NET run now, whichever application's; and how many of the ASP.NET AppDomains whose queues
  the .NET Framework side watches have waited a second or more too: their applications' logs say so once a wait passes
  two seconds (451). Then what to do: with every thread the pool may have busy, have pages await rather than block;
  else, once an application's requests run on the pool, raise `MinPoolThreads`, and otherwise the pool's minimum, with
  `ThreadPool.SetMinThreads` in `Application_Start`. On a .NET Framework host only, in the log of the host that started
  last: once while what the host queued waits, at most once a minute, ending `{n} more since the last line like this.`
  when there were more. Then, at Information (419): `What the host queued to the .NET Framework thread pool ran after
  {seconds} s.` Neither comes on a .NET 10 host, whose server, and the requests of applications on the thread pool, run
  on .NET 10's pool, which the host watches once such an application is mapped (308): the default AppDomain's queue in
  .NET Framework's pool holds none of their work there, so what is queued to it would only ever wait for its turn. See
  [threads](threads.md#the-net-framework-thread-pool).
- **Warning**, .NET Framework side (451): `What ASP.NET AppDomain {id} (host {token}) queues to the .NET Framework
  thread pool has waited over two seconds for a thread: ...`, which goes on to say how many of the pool's threads are
  busy and its limits; what of the application's waits meanwhile, what follows an await in its pages, the tasks they
  start and its timers, and on a .NET Framework host that the server's own work gets a thread only in its turn; how many
  calls into this AppDomain run now, of how many into ASP.NET; and, when the .NET Framework side watches other queues,
  how many of them have waited a second or more too, as the pool serves the queue of each AppDomain in turn: `... of the
  other queues watched, the host's among them, {slow} of {others} have waited a second or more too.`, the host's only on
  a .NET Framework host. Then what to do: with every thread the pool may have busy, have pages await rather than block;
  for an application with `ThreadPool` on a .NET Framework host, raise its `MinPoolThreads`; and otherwise the pool's
  minimum, with `ThreadPool.SetMinThreads` in its `Application_Start`. On either host, in the log of the AppDomain's
  application, with its `{VirtualPath}`, `{PhysicalPath}`, `{AppId}` and `{Token}`: once while what the AppDomain queued
  waits, at most once a minute for each AppDomain, so twice a minute for an application while two of its AppDomains
  overlap, ending `{n} more since the last line like this.` when there were more. Then, at Information (452): `What
  ASP.NET AppDomain {id} (host {token}) queued to the .NET Framework thread pool ran after {seconds} s.`, unless the
  AppDomain unloads first. While the processors are less than 80% busy, that figure tells work queued ahead in the
  AppDomain, tens of seconds say, from a turn, about a second for each AppDomain whose work holds the pool's threads, so
  that with two or more such AppDomains a turn alone passes two seconds too. At 80% busy or more, the pool adds a thread
  only after as many seconds as it has threads, and a turn alone can take tens of seconds. The count of other queues is
  the least there were: one whose wait has only begun may be missing from it. Not seen: what waits in a pool thread's
  own queue, the tasks that thread starts, which wait at least as long as the line says; what the pool's I/O threads
  run; the first of the timers that fall due at once; what an AppDomain queues before it is watched, its start-up code
  included; AppDomains let go as they are created, or that the library didn't create; and the requests of applications
  on the thread pool, which wait in the host's queue (418) or on .NET 10's pool (308). See
  [threads](threads.md#the-net-framework-thread-pool).
- **Warning**, .NET Framework side (420): `Nothing watches whether the .NET Framework thread pool runs what is queued to
  it without delay.` Once per process, if the thread that watches the pool can't start, or should it ever end: neither
  418 nor 451 can come then.
- **Warning**, .NET Framework side (421): `{waiting} of the .NET Framework thread pool's threads wait for their clients
  at once, more than the {most} the pool is given room for: ... Are many clients slow, or gone without closing?` At most
  once a minute. See [threads](threads.md#the-net-framework-thread-pool).
- **Warning**, .NET Framework side (422): `The .NET Framework thread pool keeps its minimum at {kept} worker threads,
  not the {wanted} that it is to have, its maximum being {max}. It is to have its own minimum, or on a .NET Framework
  host the applications' MinPoolThreads if that is more, and the threads that wait for their clients. ...` Once per
  process: the pool's configuration keeps the library from making room for threads that wait for their clients, or from
  starting the threads that an application's `MinPoolThreads` asks for. See
  [threads](threads.md#the-net-framework-thread-pool).
- **Error**, .NET Framework side (423): `Changing the .NET Framework thread pool's limits for a thread that waits for
  its client failed.` At most once a minute, saying how many more there were.
- **Warning**, host side (213): `ASP.NET's response to {Path} is longer than its Content-Length says, and ends there.`
  See [responses](responses.md#a-response-that-cant-go-out-whole).
- **Warning**, host side (214): `Dropped the {Header} header, which Kestrel refused, from the response to {Path}:
  {Reason}`. The header's value is never logged. See
  [troubleshooting](troubleshooting.md#a-response-header-is-missing).
- **Warning**, host side (212): `Kestrel {Version} over connections of {Transport} lacks fields of Kestrel 2.3's HTTP
  layer or sockets transport that say at once that the server takes no more of a response: ...` Once per process, on a
  .NET Framework host whose Kestrel isn't the one the library was built against. See
  [responses](responses.md#a-client-that-has-gone).
- **Error**, host side (217): `Writing ASP.NET's response to {Path} failed; it is answered with 500.`, or (218)
  `Writing ASP.NET's response to {Path} failed after {Bytes} bytes of its body had gone out; the connection is aborted,
  so the client sees the response cut short.` See [responses](responses.md#a-response-that-cant-go-out-whole).
- **Error**, host side (207): `Reading the body of the request to {Path} failed.` Logged only for a failure that is
  neither the server refusing the body nor the client's: a stream that middleware put in place of the body failing, say.
  See [request bodies](request-bodies.md#when-reading-fails).
- **Error**, host side (206): `Reading the body of the request to {Path} before ASP.NET got the request failed, so it
  is answered with 500.` The same, for the part of the body read before ASP.NET gets the request.
- **Error**, host side (204): `The request to {Path} could not be handed to the ASP.NET application for {VirtualPath}
  at {PhysicalPath}; it is answered with 500.`
- **Error**, host side (208): `Reading the body of the request to {Path} for ASP.NET failed; the application's read
  throws HttpException 500.` Its message is `The server could not read the request's body. Its log has the details.`
- **Error**, host side (209): `Receiving ASP.NET's response to {Path} failed; ASP.NET is told the client has gone.` As
  [responses](responses.md#a-client-that-has-gone) describes.
- **Error**, host side (210): `Closing the connection of the request to {Path} for ASP.NET failed.`
- **Error**, host side (211): `ASP.NET's {Callback} callback failed for a request the host could not find.` A fault of
  the library's.
- **Warning**, .NET Framework side (424): `A thread abort ended the request to {path} in ASP.NET AppDomain {id} (host
  {token}){outcome} The thread goes on to the next request.` At most once a minute for each AppDomain, ending `{n} more
  since the last line like this.` when there were more. `{outcome}` says what the client got: `, and ASP.NET ended the
  response as when a page throws, with status {status}.`, or ` before ASP.NET had ended it, and the host answers it with
  500, or cuts the response short if part of it has gone out.` The abort may be the page's own, or one that code
  aborting threads it doesn't own aimed at an earlier request: see
  [threads](threads.md#threadabort-responseend-and-executiontimeout).
- **Error**, .NET Framework side (425): `Processing the request to {path} in ASP.NET AppDomain {id} (host {token})
  failed.`, or, for a request that could not even be read, `Processing a request in ASP.NET AppDomain {id} (host
  {token}) failed before it was read.` A fault of the library's, or a request value that the AppDomain couldn't
  deserialize, whose exception says `The request value "{name}" couldn't be deserialized in ASP.NET's AppDomain:
  {reason}`. See [values from the host](values.md#when-a-value-cant-cross).
- **Error**, .NET Framework side (426): `The response of ASP.NET AppDomain {id} (host {token}) to {path} is not whole,
  as part of it could not be sent.` See [responses](responses.md#a-response-that-cant-go-out-whole). Not for a thread
  abort that comes while the response is being sent: the Warning about the abort reports that, and this line comes at
  Debug.
- **Error**, .NET Framework side (428): `Handing the end of the response of ASP.NET AppDomain {id} (host {token}) to
  {path} to the host failed.` ASP.NET also reports it to its health monitoring. Not for a thread abort, which goes on to
  end the request: the Warning about the abort reports that, and this line comes at Debug.
- **Warning**, .NET Framework side (430): `ASP.NET AppDomain {id} gets no account for requests without a signed-in
  user.` Windows would not give ASP.NET the host's account for anonymous requests. See
  [sign-in](sign-in-and-certificates.md#anonymous-requests-impersonation-and-file-permissions).

### When an AppDomain unloads

- **Information**, .NET Framework side (432): `ASP.NET AppDomain {id} unloading (host {token}): {ShutdownReason}`, once
  for each AppDomain. `{ShutdownReason}` is ASP.NET's reason for every recycle: `ConfigurationChange`,
  `BinDirChangeOrDirectoryRename`, `UnloadAppDomainCalled` and so on. It ends `, immediately` if ASP.NET stops the
  library in the AppDomain without letting it finish first, which it does only when the AppDomain unloads before ASP.NET
  could stop it the usual way.
- **Warning**, .NET Framework side (433): `ASP.NET's shutdownTimeout has run out with {count} call(s) of the host's
  still running in ASP.NET AppDomain {id} (host {token}), for {vpath} at {ppath}.`, followed by what comes of it: `It
  unloads once they have returned, however long that takes.`, or, where the warning about `shutdownTimeout` above came
  as the AppDomain came up, that ASP.NET may unload it while a request is still in it, which ends the process. See
  [`hostingEnvironment`](web-config.md#hostingenvironment).
- **Information**, host side (135): `The ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) has
  unloaded, {Seconds} s after ASP.NET began to unload it.`
- **Warning**, host side (136): `The ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) began to
  unload {Seconds} s ago, and is still loaded, with all it holds, though no call into it runs: ASP.NET waits for
  requests of its own to end, asynchronous ones say. Do its pages wait for something that doesn't come?` A minute after
  ASP.NET began to unload it, if it is still there. Each such AppDomain keeps its memory, and its app ID, until it goes.
- **Error**, .NET Framework side: (434) `Starting to unload ASP.NET AppDomain {id} (host {token}) failed.`, (435)
  `Stopping the ASP.NET AppDomain of host {token} failed.` or (436) `Letting ASP.NET AppDomain {id} (host {token})
  unload, as the host's last call into it has returned, failed.`

### Under `Overlapped` only

[Recycling](recycling.md#overlapped) has what each of these means for the application.

- **Information**, .NET Framework side (438): `ASP.NET is to unload AppDomain {id} (host {token}): {reason}; it serves
  until another has taken over.`
- **Information**, host side (125): `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token})
  answered {Url} with {Status} in {Elapsed} ms.` One line for each warm-up URL.
- **Warning**, host side (126): `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) answered
  {Url} with 404 in {Elapsed} ms: it has no such page to warm up. Is the URL in WarmUpUrls mistyped?` In place of the
  line above, for a URL answered with 404, which doesn't stop the warm-up.
- **Information**, host side (103): `ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) created and
  warmed up in {Elapsed} ms; it takes over from the last (host {Last}), which unloads once its requests have
  finished.`
- **Information**, host side (120): `The application for {VirtualPath} at {PhysicalPath} is to be offline, so its
  ASP.NET AppDomain unloads before another is there.` An `App_Offline.htm` has appeared.
- **Warning**, host side (122): `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} has waited {Seconds} s
  for its turn, and the last one serves until it is there: ASP.NET creates them one at a time, and is still at another
  application's.`
- **Warning**, host side (123): `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still being created
  after {Seconds} s, and the last one serves until it is there, for {Limit} s at most. Does the application's start-up
  wait for something that one holds?` Then, if it still isn't there, (121): `The new ASP.NET AppDomain for
  {VirtualPath} at {PhysicalPath} is still being created after {Seconds} s, so the last one unloads, as it may hold
  what the new one waits for. Requests wait until that is there.`
- **Warning**, host side (124): `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still warming up
  after {Seconds} s, and the last one serves until it has. Does it wait for something that one holds?`
- **Warning**, host side (117): `The application for {VirtualPath} at {PhysicalPath} recycles over and over: ASP.NET
  was to unload {Count} AppDomains in a row within {Settled} s of their taking over, so the next starts in {Seconds} s.
  Does the application's Application_End change its bin, App_Code, App_Browsers or web.config, or delete a folder?`
- **Error**, host side (118): `A new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} could not take over, so the
  last one goes on serving, as it was; another attempt follows in {Seconds} s.`, or (119) `A new ASP.NET AppDomain for
  {VirtualPath} at {PhysicalPath} could not take over. The last one no longer serves, so the next request creates
  another.` The reason is the entry's exception:
  [troubleshooting](troubleshooting.md#an-overlapped-recycle-never-takes-over) lists them.
- **Error**, .NET Framework side (439): `The request for {url} that AppDomain {id} was to warm up with failed.`, with
  ASP.NET's error as its exception, or (425) `Processing the warm-up request for {url} in ASP.NET AppDomain {id} (host
  {token}) failed.` A thread abort that ends a warm-up request is the Warning under [While requests are
  served](#while-requests-are-served).
- **Warning**, .NET Framework side: (440) `The next AppDomain after ASP.NET AppDomain {id} (host {token}) may not have
  translations that have changed.`, (441) `Objects of App_Code's types from before a change to it may not be readable in
  ASP.NET AppDomain {id} (host {token}).`, (442) `What ASP.NET compiles for ASP.NET AppDomain {id} (host {token}), which
  is to unload, is not all kept apart from the next AppDomain's.` or (443) `ASP.NET goes on watching the files of
  ASP.NET AppDomain {id} (host {token}), which is to unload.` Each says what the next AppDomain may lack.
- **Error**, host side (133): `Having the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) serve
  until another has taken over failed, so it unloads.`
- **Error**, .NET Framework side (444): `Holding off the unloading of ASP.NET AppDomain {id} (host {token}) failed, so
  it unloads.`

### When the host stops

The same lines come as the host is disposed of, if it never stopped: when it fails to start, say.

- **Information**, host side (127): `Stopping the ASP.NET application for {VirtualPath} at {PhysicalPath} with {Count}
  call(s) into ASP.NET still running; waiting up to {Timeout} for its AppDomains to unload.` Only if any are running.
- **Information**, host side (132): `ASP.NET for {VirtualPath} at {PhysicalPath} stopped in {Elapsed} ms.`
- **Warning**, host side (128): `An ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} was still being created after
  {Timeout}; it will unload once created.`
- **Warning**, host side, one for each AppDomain still loaded once `ShutdownTimeout` has run out: (129) `The ASP.NET
  AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) did not unload within {Timeout}: ASP.NET had not begun
  to unload it.`, (130) `... did not unload within {Timeout}: ASP.NET began to unload it {Seconds} s before, and {Count}
  call(s) into it were still running.`, or (131) `... did not unload within {Timeout}: ASP.NET began to unload it
  {Seconds} s before, and with no call into it running, waits for requests of its own to end, asynchronous ones say.`
  See `ShutdownTimeout` in [starting and stopping](starting-and-stopping.md#stopping-the-host).

### When the process ends at once

- **Error**, .NET Framework side (448): `A thread that an ASP.NET application has run on, in AppDomain {name}, can't
  stop impersonating (error {code}), so the process ends.` `{code}` is the Win32 error. The process then ends with
  `Environment.FailFast`, whose message goes to the Windows Application event log. See
  [threads](threads.md#each-request-starts-on-a-clean-thread).

### Debug

At Debug the host side adds:

- (134) `The ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) retired with {Active} call(s) into it
  still running.`, as ASP.NET begins to unload it;
- (201) `No ASP.NET AppDomain could be had for the request to {Path}, so it is answered with 500.`, after the line that
  says why;
- (202) `Calling into the ASP.NET application for {VirtualPath} with the request to {Path} failed before ASP.NET had
  taken the request; it is tried again.` and (203) `... threw as it returned, after ASP.NET had taken the request,
  which goes on.`: an application aborted the thread the call came on, after an earlier request;
- (205) `The body of the request to {Path} could not be read before ASP.NET got the request, so it is answered with
  {Status}.`: the server refused the body, or the client left;
- (215) `The response to {Path} was cut short.`: its client had gone, most likely;
- (216) `ASP.NET could not finish its response to {Path}, which is answered with 500 if none of it had gone out, and
  otherwise cut short: its client had gone, or the .NET Framework side has logged why.`;
- (220) `The ASP.NET application for {VirtualPath} at {PhysicalPath} answered {Method} {Path} with an error that says
  the request was at fault: {Status}.`: a page that isn't there, say, which ASP.NET answers with 404, the error as the
  entry's exception;
- (221) `The ASP.NET application for {VirtualPath} at {PhysicalPath} failed on {Method} {Path}, whose client has gone.`:
  the client's going may be why, the error as the entry's exception;
- (304) `One of the threads that run ASP.NET's requests ended by {Cause}, which came after its last call into ASP.NET
  had returned; nothing it was given is lost.`: on .NET Framework, an abort or an interrupt that code aimed at a request
  the thread had run, which came as the thread waited for its next. See
  [threads](threads.md#threadabort-responseend-and-executiontimeout).

The .NET Framework side adds:

- (431) `A thread came into ASP.NET AppDomain {id} (host {token}) with {what} still pending from before this request; it
  was cancelled, and the request runs as usual.`, or `A thread came to start the ASP.NET application for {vp} at {pp}
  with {what} still pending from before; it was cancelled, and the start goes on as usual.`: `{what}` is `an abort`, `an
  interrupt` or both, which code aimed at a request the thread had run. See
  [threads](threads.md#threadabort-responseend-and-executiontimeout);
- (427) `The response of ASP.NET AppDomain {id} (host {token}) to {path} is not whole, as a thread abort came while part
  of it was being sent.` and (429) `Handing the end of the response of ASP.NET AppDomain {id} (host {token}) to {path}
  to the host was cut short by a thread abort.`: the Warning about the abort reports it;
- (437) `Something an AppDomain compiled before it unloaded stays in Temporary ASP.NET Files.`;
- (404) the thread pool's limits, for every AppDomain after the first.

### What to alert on

- Every Error and Critical.
- The Warnings about threads: requests that wait (301), requests that get 503 (302), a thread pool that keeps a lower
  minimum than `MinPoolThreads` asks for (307, and 422 from the .NET Framework side), and a thread pool that keeps what
  is queued to it waiting (308, and from the .NET Framework side 418 and 451).
- An AppDomain that is still loaded a minute after ASP.NET began to unload it (136): each one keeps its memory.
- Under `Overlapped`, `could not take over` (118, 119): the old AppDomain then goes on serving, and nothing else shows
  that the application's new files aren't in use. And a warm-up URL answered with 404 (126).

ASP.NET's own error pages, tracing and health monitoring work as they do under IIS, beside this log, which has the
errors ASP.NET answers requests with too (219).
