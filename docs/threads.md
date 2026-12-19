# Threads and concurrency

An application's requests run on threads of the library's own: each gets one as soon as it comes, up to
`MaxConcurrentThreads` at once in each AppDomain, 100 per processor by default. Further requests wait without a thread,
as many as the application's `appRequestQueueLimit` lets wait, and the rest get 503.

## Where application code runs

Under IIS, ASP.NET runs requests on .NET Framework's thread pool, which starts a thread for each processor at once, and
then adds one or two a second. Here each request gets a thread of the library's own at once. So pages that wait hold up
nothing else, and a burst of requests runs without waiting for threads to come.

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
  AppDomain, which has threads of its own ([`OnChange`](recycling.md#onchange)). Under `OnChange` and `Overlapped`, a
  change to its `web.config` recycles it; a page that recycles it would wait for a thread like the rest. See
  [Recycling on demand](recycling.md#recycling-on-demand).
- **A value below 1 fails the mapping,** with an `ArgumentOutOfRangeException`: `An application needs one thread at
  least.` Set the option in `configure`, the mapping's last argument, and only there.
- **Under IIS**, the integrated pipeline allows 5,000 requests per processor, a limit its thread pool reaches only
  slowly. Here the threads come at once, so the limit counts: each takes memory ([below](#memory)).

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
  has few threads free. Here requests don't run on the pool, so only `appRequestQueueLimit` applies.
- **The setting** is in the application's `web.config`: see [web.config settings](web-config.md#httpruntime).

## Memory

Each thread has 512 KB of stack, in a 64-bit process as in a 32-bit one. That is what IIS gives a thread in a 64-bit
process, and twice what it gives one in a 32-bit process.

- **A sizing rule, not a measurement:** each page that waits holds a thread. On .NET 10 all 512 KB of each such
  thread's stack is committed memory, and the thread has its own overhead besides. Count about 0.6 GB for 1,000
  waiting pages; the figure is untested. Allow for it before raising `MaxConcurrentThreads` into the thousands.
- **In a 32-bit process** the stacks of more threads would take the address space, so the default is 500 at most there.
  Only 64-bit hosts are tested.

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
server's threads come from it too. The pool starts as many threads at once as there are processors, then adds one or
two a second.

- **The library makes up for its own waits.** While a thread of the pool waits for a client, to send more of a body or
  to take more of a response, the pool gets one more thread at once, up to 100 per processor of the machine, whatever
  processors the process may run on. Should more wait than that, the .NET Framework side logs a Warning, at most once a
  minute: `{waiting} of the .NET Framework thread pool's threads wait for their clients at once, more than the {most}
  the pool is given room for: ...`
- **The application makes up for its own.** If its pool threads wait for something else, as with a task's `Result`,
  raise the minimum in `Application_Start`, as above.
- **On .NET 10, call `SetMinThreads` from the application's code,** such as its `Global.asax` or `bin`. In the host's
  code, `ThreadPool` is .NET 10's pool, not .NET Framework's.
- **The pool is the process's,** one for all its AppDomains. So a `SetMinThreads` in one application's
  `Application_Start` holds for the whole process: for every application in it, whichever start after it. Their starts
  don't undo it: ASP.NET sets the minimum itself while it creates an AppDomain, and the library then puts back what was
  there.
- **A pool that keeps a lower minimum than the library asks for,** as one does whose minimum is forced on it by
  `ThreadPool_ForceMinWorkerThreads`, or whose maximum can't be raised, leaves the library no room to make: the .NET
  Framework side says so once, as a Warning that begins `The .NET Framework thread pool keeps its minimum at {kept}
  worker threads, though the library asked for {wanted}`.
- **If changing the pool's limits fails,** the .NET Framework side logs the Error `Changing the .NET Framework thread
  pool's limits for a thread that waits for its client failed.`, with the reason as its exception, at most once a
  minute.
- **The log has the pool's limits** as ASP.NET first comes up in the process, at Information: `The .NET Framework thread
  pool starts {min} worker threads and {minIo} for I/O without delay, and has at most {max} and {maxIo}, ...`. And
  whenever the library has put back a minimum that ASP.NET lowered: `ASP.NET lowered how many threads the .NET
  Framework thread pool starts without delay to {to} as it came up for {vp} at {pp}; it is back at ...`.
- **A pool that keeps what is queued to it waiting** is logged too. The .NET Framework side queues nothing to it once a
  second, from a thread of its own, and if that waits over a second for a thread, logs a Warning, at most once a minute:
  `What is queued to the .NET Framework thread pool has waited over a second for a thread: ...`. Then, at Information,
  how long it waited in the end. Pages that block on tasks, on a task's `Result` say, do that: raise the minimum, as
  above, or have them await.
- **Not covered:** `HttpContext.Current` and the culture in tasks that pages start, on .NET 10. The clean start that
  the next section describes is for the library's own threads only.

## Each request starts on a clean thread

- **What it starts with:** a thread with no name, `Normal` priority, in the background, that impersonates nobody, with
  nothing in its context.
- **What is put back:** after each request, and after the application's start-up code, the library restores the thread's
  impersonation, name, priority and background flag, its culture and UI culture, Windows' locale for it, and its
  `SynchronizationContext`. A page that impersonates a user and forgets to undo it doesn't have the next request run as
  that user. A culture that the application's `Init` sets, which ASP.NET leaves on the thread, stays with the request
  for which ASP.NET made that `HttpApplication`, not the next, which may be another application's. A thread with no
  culture of its own has its AppDomain's default, which `Application_Start` can set with
  `CultureInfo.DefaultThreadCurrentCulture`: the next request has that default, though the request that started the
  application goes on with the culture it had, as ASP.NET puts that back. If undoing an impersonation fails, the process
  ends: the .NET Framework side logs the Error `A thread that an ASP.NET application has run on, in AppDomain {name},
  can't stop impersonating (error {code}), so the process ends.`, if it can, and `Environment.FailFast` writes its
  message to the Windows Application event log.
- **ASP.NET sees to the rest,** `Thread.CurrentPrincipal`, as ever, though only one that a page sets. One that `Init` or
  `Application_Start` sets lives in the call's `ExecutionContext`, which the runtime discards as a call into the
  application's AppDomain returns.

## Whose context a page runs in

- **A page runs as whoever the host's middleware impersonates,** for the whole request. See
  [sign-in](sign-in-and-certificates.md#anonymous-requests-impersonation-and-file-permissions).
- **What the host's middleware puts in an `AsyncLocal`,** such as `Activity.Current`, or in the logical call context,
  doesn't reach a page: the page runs in the application's AppDomain, which has its own.
- **The application's start-up runs in no request's context,** and so as the host's account, not as the user whose
  request happens to come first.

## `Thread.Abort`, `Response.End` and `executionTimeout`

- **ASP.NET's own aborts** work as ever: `Response.End()`, `Response.Redirect(url, true)` and `Server.Transfer`.
- **The application's own `Thread.Abort`** ends its request with 500, and ASP.NET's error page says
  `Thread was being aborted.` The thread goes on to serve the next request, and no other request is lost. The .NET
  Framework side logs a Warning, at most once a minute for each AppDomain: `A thread abort ended the request to {path}
  in ASP.NET AppDomain {id} (host {token}), ...`. It names the request, not whatever aborted the thread.
- **An abort that comes after its request has ended,** from a thread that watches over the request, say, strikes no
  other request. Under IIS the next request on that thread would bear it. On .NET 10, if the thread has nothing to run
  by then, the `Thread.Abort` call waits until the thread is next used, up to 20 seconds. A late `Thread.Interrupt`,
  which would have the next wait on the thread throw, strikes no other request either. The library cancels either as the
  thread comes to its next request, or, on .NET Framework, the thread ends of it as it waits for one. The log says so at
  Debug only, and names no application, as the code that asked may be any's: `A thread came into ASP.NET AppDomain {id}
  (host {token}) with {what} still pending from before this request; ...` or `One of the threads that run ASP.NET's
  requests ended by {Cause}, ...`. See [logging](logging.md#debug).
- **`executionTimeout`,** in `httpRuntime`, ends a synchronous page or handler that runs too long, as under IIS: 110
  seconds by default, but not with `debug="true"`. ASP.NET looks about every 15 seconds, aborts the request's thread,
  and answers 500 with `Request timed out.`, which the host's log has as an application's failure, at most once a
  minute. A thread aborted as it waits for its client takes nothing else with it: the application's other requests go
  on, in the same AppDomain.

[Troubleshooting](troubleshooting.md#requests-wait) starts from requests that wait.
