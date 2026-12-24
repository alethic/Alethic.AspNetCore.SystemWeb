# Threads and concurrency

An application's requests run on dedicated threads by default: each gets one as soon as it comes, up to
`MaxConcurrentThreads` at once in each AppDomain, 100 per processor by default. Further requests wait without a thread,
as many as the application's `appRequestQueueLimit` lets wait, and the rest get 503. An application may run its requests
on the host's thread pool instead, as under IIS; `MinPoolThreads` then gives the pool enough threads for the pages that
block: see [Choosing](#choosing).

## Where application code runs

Under IIS, ASP.NET runs requests on .NET Framework's thread pool, which starts a thread for each processor at once, and
then adds one or two a second at best. Here an application's `Threads` option says which threads run its requests:
dedicated threads, `Dedicated`, the default, or the host's thread pool, [`ThreadPool`](#threadpool).

| | `Dedicated`, the default | `ThreadPool` |
| --- | --- | --- |
| A request runs on | a dedicated thread, which it gets at once | a thread of the host's thread pool: the server's thread that brings it, or another if it waited first |
| A page that blocks | holds up nothing else | holds a thread that the server and other requests need too |
| The thread pool | needs no tuning | needs a minimum above the most pages that block at once: `MinPoolThreads` |
| Each thread's stack | 512 KB, on .NET 10 all of it committed | the host's default: on .NET 10, 1.5 MB, all of it committed |

With `Dedicated`, each request gets a dedicated thread at once: one that the library keeps for calls into ASP.NET and
runs nothing else on. So pages that wait hold up nothing else, and a burst of requests runs without waiting for threads
to come.

- **Not the server's threads, nor the pool's.** Pages that wait hold up neither the server nor the host's other
  endpoints. Pages that compute share the processors with them.
- **A request holds its thread** while its code runs or waits, for a database, say, or for its client to send more or
  to take more, until it ends. An asynchronous page or handler gives the thread back at its first `await`.
- **The threads** are background threads, with no name, and 512 KB of stack each. One with nothing to run ends after
  20 seconds.
- **They are the process's,** shared by all its applications. Each application has its own limit on how many it uses
  at once, below.

## `MaxConcurrentThreads`

An application that has many requests wait at once, as with synchronous long polling, needs more threads than the
default. This mapping raises the limit to 5,000:

```csharp
app.MapSystemWeb("/", @"C:\sites\legacy", options => options.MaxConcurrentThreads = 5000);
```

The line is the same on both targets. On .NET 10 the mapping goes after `builder.Build()`; on .NET Framework, in
`Configure`.

At most `MaxConcurrentThreads` of an application's requests hold a thread at once, in each AppDomain. The default is
100 for each processor the process may run on, and no more than 500 in a 32-bit process.

- **Each AppDomain has as many.** While two copies of an application run side by side, under
  [`Overlapped`](recycling.md#overlapped), each has that many.
- **Further requests wait,** without a thread, until one is free. The host logs a Warning, at most once a minute:
  `Requests to the ASP.NET application for {VirtualPath} at {PhysicalPath} wait, as it has all {Count} threads it may
  have at once: see MaxConcurrentThreads. Do its pages wait for something that doesn't come?`
- **A request whose client gives up** stops waiting, and never runs.
- **A recycle helps when every page hangs.** Once the application recycles, the requests that wait go on to the next
  AppDomain, which may have as many threads again ([`OnChange`](recycling.md#onchange)). Under `OnChange` and
  `Overlapped`, a change to its `web.config` recycles it; a page that recycles it would wait for a thread like the rest.
  See [Recycling on demand](recycling.md#recycling-on-demand). With `ThreadPool` the next AppDomain's threads are the
  same pool's as those the hung pages hold, so it helps only as far as the pool has threads to spare.
- **A value below 1 fails the mapping,** with an `ArgumentOutOfRangeException`: `An application needs one thread at
  least.` Set the option in `configure`, the mapping's last argument, and only there.
- **Under IIS**, the integrated pipeline allows 5,000 requests per processor, a limit its thread pool reaches only
  slowly. Here dedicated threads come at once, so the limit counts: each takes memory ([below](#memory)).
- **With `ThreadPool`** the threads it counts are the host's thread pool's: raise `MinPoolThreads` along with it
  ([below](#the-thread-pools-minimum)).

## The wait queue

```xml
<configuration>
    <system.web>
        <httpRuntime targetFramework="4.8" appRequestQueueLimit="10000" />
    </system.web>
</configuration>
```

As many requests may wait for a thread as the application's `appRequestQueueLimit` lets wait: 5,000 by default. Further
requests get 503, with no body, and the host logs a Warning, at most once a minute:
`Requests to the ASP.NET application for {VirtualPath} at {PhysicalPath} get 503, as {Count} wait for a thread already,
as many as its appRequestQueueLimit lets wait. Do its pages wait for something that doesn't come?`

- **A request whose client gives up** leaves the queue, and makes room for another.
- **ASP.NET's own queue doesn't hold requests back.** Under IIS's classic pipeline it holds them while the thread pool
  has few threads free. Here the library hands requests past it, whichever threads they run on, so only
  `appRequestQueueLimit` applies.
- **The setting** is in the application's `web.config`: see [web.config settings](web-config.md#httpruntime).

## `ThreadPool`

```csharp
using Alethic.AspNetCore.SystemWeb;
// ...
app.MapSystemWeb("/", @"C:\sites\legacy", options =>
{
    options.Threads = SystemWebThreads.ThreadPool;

    // more threads without delay than the pages that block at once, and room for the rest
    options.MinPoolThreads = 600;
});
```

`SystemWebThreads` is in the namespace `Alethic.AspNetCore.SystemWeb`. The lines are the same on both targets. On
.NET 10 the mapping goes after `builder.Build()`; on .NET Framework, in `Configure`.

The application's requests run on the host's thread pool, as under IIS. Each runs on the server's thread that brings it,
with nothing handed over, unless it has waited for something first ([below](#what-runs-where)). On .NET 10 that pool is
.NET 10's, not the one that the application's own code calls `ThreadPool`, and a page finds
`Thread.CurrentThread.IsThreadPoolThread` `false`; on .NET Framework it is the process's one pool, where a page finds
that property `true`, as under IIS. A page that blocks holds one of the pool's threads, which the server needs too, to
take requests and to send responses. So the pool has to start more threads without delay than the most pages that block
at once, which the application asks for with `MinPoolThreads` ([below](#the-thread-pools-minimum)).

### What runs where

- **A request** runs on the server's thread that brings it, until an asynchronous page or handler first awaits. If the
  request has waited for something before ASP.NET gets it, for the first part of its body, for an AppDomain or for its
  turn ([`MaxConcurrentThreads`](#maxconcurrentthreads)), it goes on on a thread of the pool's, rather than on whichever
  thread ended the wait.
- **The thread goes back** with what the library puts back of it ([below](#each-request-starts-on-a-clean-thread)).
- **The application's start-up code,** its `PreApplicationStartMethod` and `AppInitialize`, runs as with `Dedicated`: on
  a dedicated thread, or, for the first AppDomain with [`StartImmediately`](starting-and-stopping.md#startimmediately),
  on the one that maps the application. `Application_Start` comes with an AppDomain's first request, on that request's
  thread. Once an attempt to hand a request to ASP.NET has failed, each attempt after it goes to a new dedicated thread.
  The warm-up of an [`Overlapped`](recycling.md#overlapped) recycle runs on the pool.
- **`MaxConcurrentThreads`** counts the requests in ASP.NET at once, in each AppDomain, and the rest wait for their turn
  without a thread, as with `Dedicated`.

### The thread pool's minimum

The pool starts as many threads without delay as there are processors. Pages that block take those, and meanwhile the
server waits with them: it neither takes another request nor sends the responses of those that are done, until the pool
has added more, one or two a second at best. Either host's pool adds them that fast only while the machine as a whole,
or on .NET Framework the processors that the process may run on, is less than 80% busy; busier, with its threads all
held, it adds one only once nothing has been taken from its queue for as many seconds as it has threads: with 16, one
every 16 seconds at most. So have the pool start more without delay, with `MinPoolThreads`, as above.

- **A sizing rule, not a measurement:** count the most pages that block at once, and on .NET 10 those that wait for
  their clients, however fast ([below](#waits-for-the-client-on-net-10)). Then add room for the server and for the
  requests that don't block: some 100 threads, say.
- **The minimum is the process's,** as the pool is: the most that an application of the process asks for holds for all
  of them, until the process ends, after the application that asked for it has stopped too. A higher minimum that the
  pool has already, from the host's own code say, stays. The line that says which threads run an application's requests
  says what it asks for, and the most: `... The application asks for {MinPoolThreads} with MinPoolThreads, and the most
  that an application of the process asks for is {MostMinPoolThreads}.`
- **On .NET 10** the pool is .NET 10's, which has the minimum as the application is mapped, before its first AppDomain.
  Nothing of ASP.NET's touches that pool.
- **On .NET Framework** it is the process's one pool, whose minimum ASP.NET sets to one thread per processor as it comes
  up in an AppDomain, for any application of the process, recycles included. Once ASP.NET has come up for an application
  on the thread pool, and each time after that, the library puts the minimum back, to no less than `MinPoolThreads`
  ([below](#the-net-framework-thread-pool)): meanwhile, which may be seconds, the pool has only ASP.NET's minimum. An
  application's own `SetMinThreads` with less holds only until the library next sets the pool's limits.
- **The library raises no maximum for it.** With a maximum below the minimum asked for, either host's pool starts as
  many threads as it may have. A pool that keeps a lower minimum is logged. On .NET 10 the host logs a Warning as the
  application is mapped, `.NET 10's thread pool starts {Kept} worker threads without delay, not the {Asked} that the
  ASP.NET application for {VirtualPath} at {PhysicalPath} asks for with MinPoolThreads, ...`, which says why: the
  process runs on the Windows thread pool, which has no minimum; the pool starts as many as it may have, its maximum,
  which the host has set lower; or a minimum forced on it, by `System.Threading.ThreadPool.MinThreads` in the host's
  `runtimeconfig.json` or `DOTNET_ThreadPool_ForceMinWorkerThreads`, keeps it lower, whatever the maximum. On .NET
  Framework the .NET Framework side says so once ([below](#the-net-framework-thread-pool)).
- **With `Dedicated`** the option fails the mapping as the host starts, with an `InvalidOperationException`: `The
  ASP.NET application for {VirtualPath} can't have a MinPoolThreads of {MinPoolThreads} with its Threads at Dedicated:
  ...`. The application's pages hold no thread of the pool's. Set its `Threads` to `ThreadPool`, or leave
  `MinPoolThreads` at 0.
- **The host's own `SetMinThreads`** works too, before the application is mapped, with the I/O threads the pool has: on
  .NET 10, `SetMinThreads` refuses more than 1,000 of them. On .NET Framework the library takes what it finds then for
  the host's own, and puts it back as it puts back `MinPoolThreads`.
- **A page that blocks on a task it starts,** as with `client.GetStringAsync(url).Result`, counts twice on a .NET
  Framework host, as what the task runs needs a thread of the same pool. On .NET 10 it counts once: the task runs on
  .NET Framework's pool, which `MinPoolThreads` doesn't reach, and of which the pages hold no thread. Should that pool
  be short of threads all the same, the .NET Framework side says so in the application's log, on either host, naming the
  AppDomain, once what the AppDomain queues to the pool has waited over two seconds; on .NET 10 the application then
  raises the pool's minimum in `Application_Start` ([below](#the-net-framework-thread-pool)).
- **More than 100 pages per processor that block at once** need [`MaxConcurrentThreads`](#maxconcurrentthreads) raised
  too, or the rest wait for their turn.
- **A pool that is short of threads** is logged. On .NET 10 the host watches .NET 10's pool once an application on the
  thread pool is mapped: it queues nothing to it once a second, from a thread of its own, and if that waits over a
  second for a thread, logs a Warning, at most once a minute, with the pool's limits and how many calls into ASP.NET
  run: `What is queued to .NET 10's thread pool has waited over a second for a thread: it has {Threads} threads, which
  are busy, and {Pending} work items wait. ...`. Then, at Information, how long it waited in the end: `What was queued
  to .NET 10's thread pool ran after {Seconds} s.` On .NET Framework, where pages run on .NET Framework's pool, the .NET
  Framework side's Warning about what the host queues to that pool, the requests among them, `What the host queues to
  the .NET Framework thread pool has waited over two seconds for a thread: ...`, names `MinPoolThreads`, and so does the
  application's own, about what follows an await in its pages, say: `What ASP.NET AppDomain {id} (host {token}) queues
  to the .NET Framework thread pool has waited over two seconds for a thread: ...`
  ([below](#the-net-framework-thread-pool)).

### The thread pool's maximum, on .NET Framework

ASP.NET sets the most threads the pool may have to 100 per processor as it comes up in an AppDomain, as many as
`MaxConcurrentThreads` lets into one by default in a 64-bit process. Pages that block could then take every thread the
pool may have, for good, and nothing would run on it again: not the server, nor what the pages wait for. So once an
application's requests run on the thread pool, the library puts back the most the pool had apart from ASP.NET, for as
long as the process runs, and the .NET Framework side says so at Information whenever it went down: `As ASP.NET came up
for {vp} at {pp}, the .NET Framework thread pool's maximum went down to {most} worker threads; it may have {max} again,
...`.

- **A maximum of the host's own** is set in its code before the first application starts. One set while ASP.NET comes up
  in an AppDomain, for any application of the process, counts as ASP.NET's: one that an application's
  `PreApplicationStartMethod` or `AppInitialize` sets, say, or an `Application_Start` that runs just then. A lower one
  is put back once ASP.NET has come up, and a higher one lasts until ASP.NET next comes up.

### Waits for the client, on .NET 10

A page that waits for its client, to send more of its body or to take more of its response, holds its thread meanwhile.
It waits, however fast its client, whenever it reads past what the host has read ahead, or flushes, before its end, with
more than 256 KB of its response or a file over 64 KB still on the way ([responses](responses.md#flushing)): for the
host to read on or to send, which runs on the server's pool too. On .NET Framework the pool has room for another thread
for each such page ([below](#the-net-framework-thread-pool)). On .NET 10 nothing makes up for it, as the thread is
.NET 10's: count such pages in `MinPoolThreads`. With more of them at once than the pool has threads, they wait for
threads that they hold themselves, and so does everything else on the pool, until it has added more.

### Inline scheduling

- **Kestrel 2.3, on .NET Framework, with `ApplicationSchedulingMode.Inline`** would run pages on its I/O threads, and a
  page that waits for its client to take what it writes would wait for the very thread it holds. So the mapping fails as
  the host starts, with an `InvalidOperationException`: `The ASP.NET application for {VirtualPath} can't have its
  Threads at ThreadPool, as Kestrel's ApplicationSchedulingMode is Inline: ...`. Leave `ApplicationSchedulingMode` at
  `Default`, or the application at `Dedicated`.
- **Kestrel's sockets, on .NET 10, with `UnsafePreferInlineScheduling`,** would run a page on the thread that read its
  request, unless the request waited first, and a page that waits for more of its body would wait for the very thread it
  holds: nothing more is read from the connection meanwhile. Such a page stood still until Kestrel gave the request up,
  as its body came too slowly (`MinRequestBodyDataRate`). So the mapping fails as the host starts, with an
  `InvalidOperationException`: `The ASP.NET application for {VirtualPath} can't have its Threads at ThreadPool, as
  Kestrel's sockets have UnsafePreferInlineScheduling on: ...`. Leave `UnsafePreferInlineScheduling` off, or the
  application at `Dedicated`.
- **HTTP.sys's `UnsafePreferInlineScheduling`,** on .NET 10, is allowed: a page then runs on the thread that read its
  request, unless the request waited first, and HTTP.sys reads the rest of its body by I/O of its own. That is untested
  under load, and not run by the suite. See [Servers](servers.md).

### A 32-bit host, on .NET 10

A 32-bit .NET 10 host can't use `ThreadPool`: the .NET Framework runtime commits all the stack of a .NET 10 thread that
enters it, 1.5 MB, and some 550 of them take all the address space. The mapping fails with an
`InvalidOperationException`: `The ASP.NET application for {VirtualPath} can't have its Threads at ThreadPool in a 32-bit
process: ...`.

## Memory

Each dedicated thread has 512 KB of stack, in a 64-bit process as in a 32-bit one. That is what IIS gives a thread in a
64-bit process, and twice what it gives one in a 32-bit process.

- **A sizing rule, not a measurement:** each page that waits holds a thread. On .NET 10 all 512 KB of each such
  thread's stack is committed memory, and the thread has its own overhead besides. Count about 0.6 GB for 1,000
  waiting pages; the figure is untested. Allow for it before raising `MaxConcurrentThreads` into the thousands.
- **With `ThreadPool` on .NET 10,** a page that waits holds a thread of .NET 10's, whose whole stack the .NET Framework
  runtime commits: 1.5 MB by default, so count about 1.6 GB for 1,000 waiting pages; the figure is untested.
  `DOTNET_Thread_DefaultStackSize=80000`, hexadecimal, in the host's environment before it starts, gives each thread
  that .NET 10 starts 512 KB instead, the thread pool's among them, which run the application's requests; only the
  process's first thread keeps 1.5 MB. Count about 0.6 GB for 1,000 waiting pages then.
- **In a 32-bit process** the stacks of more threads would take the address space, so the default is 500 at most there,
  and a .NET 10 host can't use `ThreadPool` ([above](#a-32-bit-host-on-net-10)). Only 64-bit hosts are tested.

## The .NET Framework thread pool

A complete `Global.asax`, which raises the pool's minimum as the application starts:

```aspx
<%@ Application Language="C#" %>
<%@ Import Namespace="System.Threading" %>
<script runat="server">
    protected void Application_Start()
    {
        ThreadPool.SetMinThreads(100, 100);
    }
</script>
```

What follows an `await`, and the tasks that pages start, run on .NET Framework's thread pool. On .NET Framework the
server's threads come from it too, and so, with [`SystemWebThreads.ThreadPool`](#threadpool), do the application's
requests. The pool starts as many threads at once as there are processors, then adds one or two a second at best.

- **The library makes up for its own waits.** While a thread of the pool waits for a client, to send more of a body or
  to take more of a response, the pool gets room for one more thread at once, up to 100 per processor of the machine,
  whatever processors the process may run on. Should more wait than that, the .NET Framework side logs a Warning, at
  most once a minute: `{waiting} of the .NET Framework thread pool's threads wait for their clients at once, more than
  the {most} the pool is given room for: ...`. With `SystemWebThreads.ThreadPool` on .NET 10, a page's thread is
  .NET 10's, which nothing makes up for ([above](#waits-for-the-client-on-net-10)).
- **The application makes up for its own.** If its pool threads wait for something else, as with a task's `Result`,
  raise the minimum in `Application_Start`, as above.
- **On .NET 10, call `SetMinThreads` from the application's code,** such as its `Global.asax` or `bin`. In the host's
  code, `ThreadPool` is .NET 10's pool, not .NET Framework's: the one that runs the requests of an application with
  `SystemWebThreads.ThreadPool`, and that its `MinPoolThreads` sets.
- **The pool is the process's,** one for all its AppDomains. So a `SetMinThreads` in one application's
  `Application_Start` holds for the whole process: for every application in it, whichever start after it. Their starts
  don't undo it: ASP.NET sets the minimum itself while it creates an AppDomain, and the library then puts back what was
  there.
- **Each AppDomain has a queue of its own** in the pool, and the pool hands its threads to the queues in turn. A queue
  with nothing ahead of it waits about one added thread for each AppDomain whose work holds threads: up to a second
  while the processors are less than 80% busy. So with two such AppDomains its wait can just pass two seconds, and with
  three or more it does; at 80% busy or more, it does whenever the pool must add a thread. An idle application then logs
  that what it queues has waited too, and its line, described below, counts the other queues that have waited a second
  or more.
- **A pool that keeps a lower minimum than the library would give it,** as one does whose minimum is forced on it by
  `ThreadPool_ForceMinWorkerThreads`, or whose maximum can't be raised, leaves the library no room to make, nor the
  threads started that the option asks for: the .NET Framework side says so once, as a Warning that begins `The .NET
  Framework thread pool keeps its minimum at {kept} worker threads, not the {wanted} that it is to have`. A maximum
  below an application's `MinPoolThreads`, for which the library raises no maximum, has the same Warning, with as many
  threads started as the pool may have.
- **If changing the pool's limits fails,** the .NET Framework side logs the Error `Changing the .NET Framework thread
  pool's limits for a thread that waits for its client failed.`, with the reason as its exception, at most once a
  minute.
- **The log has the pool's limits** as ASP.NET first comes up in the process, at Information: `The .NET Framework thread
  pool starts {min} worker threads and {minIo} for I/O without delay, and has at most {max} and {maxIo}, ...`. And
  whenever the library has put back a minimum that the host's or an application's own code had set, and ASP.NET lowered,
  though not one that only `MinPoolThreads` asks for: `ASP.NET lowered how many threads the .NET Framework thread pool
  starts without delay to {to} as it came up for {vp} at {pp}; it is back at ...`.
- **A pool that keeps what is queued to it waiting** is logged too. The .NET Framework side has a thread of its own in
  the default AppDomain, the probe, named `.NET Framework thread pool probe`, which looks twice a second. For each
  ASP.NET AppDomain, from the moment the library has created it, the probe queues nothing to the pool from inside that
  AppDomain, into the AppDomain's own queue: one at a time, a second after the last ran. If that waits over two seconds
  for a thread, the .NET Framework side logs a Warning in the application's log, with how many calls into the AppDomain
  and into ASP.NET run, and how many of the other queues it watches have waited a second or more too: `What ASP.NET
  AppDomain {id} (host {token}) queues to the .NET Framework thread pool has waited over two seconds for a thread:
  {busy} of its threads are busy, of the {max} it may have, and beyond the {min} it starts without delay it adds one or
  two a second at best. ...`. It does so once while that lasts, at most once a minute for each AppDomain, and then, at
  Information, says how long it waited in the end. On a .NET Framework host the host's own queue, where the server's own
  work waits, and with `SystemWebThreads.ThreadPool` the requests, gives the same two lines, in the log of the host that
  started last: `What the host queues to the .NET Framework thread pool has waited over two seconds for a thread: ...`.
  Pages that block on tasks, on a task's `Result` say, do that: raise the minimum, as above, or have them await. On a
  .NET Framework host, with `SystemWebThreads.ThreadPool`, so do pages that block at all: raise `MinPoolThreads`
  ([above](#the-thread-pools-minimum)), which the Warnings then name. With every thread busy that the pool may have,
  they say to have pages await rather than block.
- **Two seconds, not one,** as a queue may wait about a second for its turn alone (above): at one, every other
  application would say so whenever one application's pages held the pool's threads. A garbage collection or a suspended
  process that lasts two seconds gives the line too, rightly: what was queued did wait.
- **What the probe doesn't see:** what waits in a pool thread's own queue, where the tasks that the thread starts go,
  and which other threads take only once the AppDomain's queue is empty, so that those wait at least as long as the line
  says; the pool's I/O threads, which run registered waits, such as those of the library's asynchronous reads and
  flushes; the first of the timers that fall due at once, which the pool runs from a queue of its own; what an AppDomain
  queues before it is watched, its start-up code included, which runs as ASP.NET creates it; and AppDomains that are let
  go as they are created, or that the library didn't create.
- **Not covered:** `HttpContext.Current` and the culture in tasks that pages start, on .NET 10. What the next section
  describes is for the threads that requests run on, not for the tasks.

## Each request starts on a clean thread

- **What it starts with:** with `Dedicated`, a thread with no name, `Normal` priority, in the background, that
  impersonates nobody but whom the host's middleware does ([below](#whose-context-a-page-runs-in)), with nothing in its
  context. With `ThreadPool`, a thread of the host's thread pool, as the host's middleware leaves it.
- **What is put back:** after each request, and after the application's start-up code, in either mode, the library
  restores the thread's impersonation, name, priority and background flag, its culture and UI culture, Windows' locale
  for it, and its `SynchronizationContext`. A page that impersonates a user and forgets to undo it doesn't have the next
  request run as that user. A culture that the application's `Init` sets, which ASP.NET leaves on the thread, stays with
  the request for which ASP.NET made that `HttpApplication`, not the next, which may be another application's. A thread
  with no culture of its own has its AppDomain's default, which `Application_Start` can set with
  `CultureInfo.DefaultThreadCurrentCulture`: the next request has that default, though the request that started the
  application goes on with the culture it had, as ASP.NET puts that back. If undoing an impersonation fails, the process
  ends: the .NET Framework side logs the Error `A thread that an ASP.NET application has run on, in AppDomain {name},
  can't stop impersonating (error {code}), so the process ends.`, if it can, and `Environment.FailFast` writes its
  message to the Windows Application event log.
- **ASP.NET sees to the rest,** `Thread.CurrentPrincipal`, as ever, though only one that a page sets. One that `Init` or
  `Application_Start` sets lives in the call's `ExecutionContext`, which the runtime discards as a call into the
  application's AppDomain returns.

## Whose context a page runs in

- **A page runs as whoever the host's middleware impersonates,** but only on its request's thread. By default, a task it
  starts, and what it does after an `await` that goes on on another thread, run as the host's account. The call into the
  application's AppDomain keeps the thread's account, but that AppDomain's execution context has no record of it, so it
  doesn't flow. See [sign-in](sign-in-and-certificates.md#anonymous-requests-impersonation-and-file-permissions).
- **An application with `<identity impersonate="true"/>`** runs as the request's account instead: the signed-in one, or
  the host's for an anonymous request. ASP.NET impersonates it on each thread that it runs the request on, after an
  `await` too, but not in a task that the page starts. Only the request's thread is tested, and without middleware that
  impersonates.
- **In a .NET Framework host,** `<alwaysFlowImpersonationPolicy enabled="true"/>` in the `<runtime>` section of the
  host's `.exe.config` has the thread's account flow: a page's tasks, and what it does after an `await`, then run as
  whom the host's middleware impersonates. The policy is the whole process's, so the host's own code flows the account
  too. That was tried in a .NET Framework host, though the suite doesn't run it, and is untested in a .NET 10 host.
- **What the host's middleware puts in an `AsyncLocal`,** such as `Activity.Current`, or in the logical call context,
  doesn't reach a page: the page runs in the application's AppDomain, which has its own. What a page needs of it, the
  host gives it as a [request value](values.md#request-values), which the page finds in `Items`.
- **The application's start-up runs in no request's context,** and so as the host's account, not as the user whose
  request happens to come first.

## `Thread.Abort`, `Response.End` and `executionTimeout`

- **ASP.NET's own aborts** work as ever: `Response.End()`, `Response.Redirect(url, true)` and `Server.Transfer`.
- **The application's own `Thread.Abort`** ends its request with 500, and ASP.NET's error page says
  `Thread was being aborted.` The thread goes on to serve the next request, or with `ThreadPool` goes back to the
  server, and no other request is lost. The .NET Framework side logs a Warning, at most once a minute for each
  AppDomain: `A thread abort ended the request to {path} in ASP.NET AppDomain {id} (host {token}), ...`. It names the
  request, not whatever aborted the thread.
- **With `Dedicated`, an abort that comes after its request has ended,** from a thread that watches over the request,
  say, strikes no other request. Under IIS the next request on that thread would bear it. On .NET 10, if the thread has
  nothing to run by then, the `Thread.Abort` call waits until the thread is next used, up to 20 seconds. A late
  `Thread.Interrupt`, which would have the next wait on the thread throw, strikes no other request either. The library
  cancels either as the thread comes to its next request, or, on .NET Framework, the thread ends of it as it waits for
  one. The log says so at Debug only, and names no application, as the code that asked may be any's: `A thread came
  into ASP.NET AppDomain {id} (host {token}) with {what} still pending from before this request; ...` or `One of the
  threads that run ASP.NET's requests ended by {Cause}, ...`. See [logging](logging.md#debug).
- **`executionTimeout`,** in `httpRuntime`, ends a synchronous page or handler that runs too long, as under IIS: 110
  seconds by default, but not with `debug="true"`. ASP.NET looks about every 15 seconds, aborts the request's thread,
  and answers 500 with `Request timed out.`, which the host's log has as an application's failure, at most once a
  minute. A thread aborted as it waits for its client takes nothing else with it: the application's other requests go
  on, in the same AppDomain.

## Choosing

| If | Use |
| --- | --- |
| Pages block, for long or often, on databases, services or tasks they start | `Dedicated` |
| How many pages block at once is not known | `Dedicated` |
| Pages are quick and rarely block, and `MinPoolThreads` is above the most that do at once | `ThreadPool` |
| Kestrel runs applications inline: 2.3's `Inline`, or its sockets' `UnsafePreferInlineScheduling` | `Dedicated` |
| The host is a 32-bit .NET 10 process | `Dedicated` |

[Troubleshooting](troubleshooting.md#requests-wait) starts from requests that wait.
