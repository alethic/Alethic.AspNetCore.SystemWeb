# Logging

The library logs through the host's own logging, in two categories: `Alethic.AspNetCore.SystemWeb` for its part in the
host, and `Alethic.AspNetCore.SystemWeb.Shim` for the .NET Framework side, its part inside ASP.NET. On .NET 10 its
messages show wherever the host's own do. A .NET Framework host has to add a log provider first.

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

With this `appsettings.json`, a .NET 10 host logs every other category from Warning up, and both of the library's from
Information up. One rule covers both, as ASP.NET Core applies a rule for a category to every category whose name begins
with it. Without a `Logging` section, `WebApplication` logs every category from Information up, the library's included.
It reads `appsettings.json` from its content root, which is the current directory unless the host sets another.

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
ASP.NET's reason for every recycle.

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

- **Plain text.** Each arrives as a single value, `{Message}`, with no named values of its own. An exception comes as
  text at the end of the message, not as the log entry's exception.
- **Levels:** Debug, Information, Warning or Error.
- **Standard error, before the log.** As it starts, until it can reach the host's log, the .NET Framework side writes to
  standard error. So if it fails to start, its error, `Bootstrap failed: {e}`, may be on standard error rather than in
  the log.
- **More than one host in a process.** The .NET Framework side's messages go to the log of the host that last started
  an application, mapped or registered, whichever host they concern. So do the host side's `Reading a request's body
  for ASP.NET failed.`, `Receiving a response from ASP.NET failed.`, `Closing the connection for ASP.NET failed.` and
  `Having an ASP.NET AppDomain serve until another has taken over failed, so it unloads.`

The host side's messages are structured, with named values such as `{VirtualPath}`, `{PhysicalPath}`, `{AppId}` and
`{Path}`, which a structured log keeps as properties. No message, on either side, has an event ID of its own: filter
by category, level and text.

## The messages, by when they appear

These are all the messages from Information up, on both sides, grouped by when they come. Each gives its level, its
side, its text with the placeholders a log fills in, and what it means. The host side logs as
`Alethic.AspNetCore.SystemWeb`, the .NET Framework side as `Alethic.AspNetCore.SystemWeb.Shim`. `{PhysicalPath}`
always ends in a backslash.

### As the host starts, and as an AppDomain comes up

- **Information**, .NET Framework side: `.NET Framework {version} ready in the default AppDomain, from {path}`. The
  .NET Framework side has started, once per process. `{path}` is the `Alethic.AspNetCore.SystemWeb.Shim.dll` in the
  `systemweb` folder.
- **Error**, .NET Framework side: `Bootstrap failed: {e}`. The .NET Framework side could not start. It may be on
  standard error rather than in the log. The mapping then fails with `Starting the System.Web bridge failed: 0x{hr}.`
  See [troubleshooting](troubleshooting.md#the-host-doesnt-start).
- **Information**, host side: `{VirtualPath} at {PhysicalPath} is ASP.NET application {AppId}.` A mapping has given
  the application its app ID. See [starting and stopping](starting-and-stopping.md#app-ids).
- **Information**, .NET Framework side: `ASP.NET AppDomain {id} up for {vpath} (host {token})`, ending
  `; it ignores changes to its files` under `Never` and for an integrated application. ASP.NET has created an AppDomain
  for the application, or set an integrated one up in the host's. `{id}` is ASP.NET's own name for the AppDomain,
  `HttpRuntime.AppDomainId`.
- **Information**, host side: `ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} created in {Elapsed} ms.` The
  AppDomain serves from now on. It follows the `up for` line.
- **Information**, host side: `ASP.NET application for {VirtualPath} at {PhysicalPath} started in the host's AppDomain
  in {Elapsed} ms.` An integrated application has started (.NET Framework only).
- **Warning**, .NET Framework side: `The application in AppDomain {id} recycles as with OnChange, not Overlapped: its
  web.config turns on compilation's optimizeCompilations, with which a new AppDomain would get the code of the one
  still serving.` See [recycling](recycling.md#overlapped).
- **Warning**, .NET Framework side: `ASP.NET may unload AppDomain {id} (host {token}) before a request has left it that
  takes longer than its shutdownTimeout: {e}`. Such a request still ends, as ASP.NET waits for it, but the AppDomain
  may then unload before the request is out of it, and that ends the host's process. This is untested. See
  [`hostingEnvironment`](web-config.md#hostingenvironment).
- **Warning**, .NET Framework side: `Whether ASP.NET has begun to unload AppDomain {id} (host {token}) could not be
  read; only ApplicationManager's table tells.`
- **Warning**, .NET Framework side: `The process has an AppDomainManager, {type}, so ASP.NET's isn't used: what a
  request sets Thread.CurrentPrincipal to may not last over an await.` Integrated only.
- **Warning**, .NET Framework side: `{file}, in the host's folder, does not load, so the application's pages can't use
  it: {e}`. Integrated only: an assembly in the host's folder, which is the application's `bin`, failed to load.

### When an application can't be created or initialized

[Starting and stopping](starting-and-stopping.md#a-broken-application-after-start) has what clients get meanwhile.

- **Error**, .NET Framework side: `ASP.NET could not initialize the application in AppDomain {id} (host {token}):
  {error}`. `{error}` is ASP.NET's own: a compile error in `App_Code`, say, or a `web.config` that doesn't parse.
- **Error**, .NET Framework side: `Creating the ASP.NET AppDomain for {vp} at {pp} failed: {e}`, or for an integrated
  application `Starting the ASP.NET application for {vp} at {pp} in the host's AppDomain failed: {e}`. `{e}` is the
  reason: a `SecurityException` for an application set to partial trust, for one.
- **Error**, host side: `Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed.` as the host
  starts, or `Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed; requests get 503 for the next
  {Seconds} s.` after it has.
- **Error**, host side: `Starting the ASP.NET application for {VirtualPath} at {PhysicalPath} in the host's AppDomain
  failed.` An integrated application could not start.
- **Warning**, host side: `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers
  its requests with the error until it unloads the AppDomain, which it does after the first; then requests get 503
  until {Seconds} s after this attempt, rather than each creating another AppDomain.`, or, where ASP.NET keeps the
  AppDomain, `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its
  requests with the error until it unloads the AppDomain.`
- **Warning**, host side: `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers
  its requests with the error until it ends the application, which stops the host.` The same, for an integrated
  application.
- **Warning**, host side: `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} began to unload as it was
  created {Count} times in a row, so requests get 503 for the next {Seconds} s. Does the application's start-up change
  its bin, App_Code, App_Browsers or web.config, or unload its AppDomain?`
- **Information**, .NET Framework side: `The ASP.NET AppDomain for {vp} at {pp} began to unload while it was created,
  and was let go.` It began to unload as it came up, after a change to the application's files, say. Another attempt
  follows.
- **Information**, host side: `The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still registered under
  app ID {AppId}; waiting up to {Seconds} s for it to go.`
- **Warning**, host side: `The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} was still registered under
  app ID {AppId} after {Seconds} s, so no new one was created; requests get 503 until it goes.`
- **Warning**, .NET Framework side: `Unregistering the ISAPIRuntime of an ASP.NET AppDomain failed: {e}`.
- **Error**, .NET Framework side: `Unloading the ASP.NET AppDomain that failed to start failed: {e}`.

### While requests are served

- **Warning**, host side: `Requests to the ASP.NET application for {VirtualPath} at {PhysicalPath} wait, as it has all
  {Count} threads it may have at once: see MaxConcurrentThreads. Do its pages wait for something that doesn't come?`
  At most once a minute. See [threads](threads.md#maxconcurrentthreads).
- **Warning**, host side: `Requests to the ASP.NET application for {VirtualPath} at {PhysicalPath} get 503, as {Count}
  wait for a thread already, as many as its appRequestQueueLimit lets wait. Do its pages wait for something that doesn't
  come?` At most once a minute. See [threads](threads.md#the-wait-queue).
- **Warning**, host side: `ASP.NET's response to {Path} is longer than its Content-Length says, and ends there.` See
  [responses](responses.md#a-response-that-cant-go-out-whole).
- **Warning**, host side: `Dropped the {Header} header, which Kestrel refused, from the response to {Path}: {Reason}`.
  The header's value is never logged. See [troubleshooting](troubleshooting.md#a-response-header-is-missing).
- **Error**, host side: `Writing ASP.NET's response to {Path} failed; it is answered with 500.` See
  [responses](responses.md#a-response-that-cant-go-out-whole).
- **Warning**, host side: `Writing ASP.NET's response to {Path} failed after it had started; the connection is
  aborted.` See [responses](responses.md#a-response-that-cant-go-out-whole).
- **Error**, host side: `Reading the body of the request to {Path} failed.` Logged only for a failure that is neither
  the server refusing the body nor the client's: a stream that middleware put in place of the body failing, say. See
  [request bodies](request-bodies.md#when-reading-fails).
- **Error**, host side: `A request could not be handed to the ASP.NET application for {VirtualPath}.` The request is
  answered with 500.
- **Error**, host side: `Reading a request's body for ASP.NET failed.` The application's read of the body throws an
  `HttpException` with 500: `The server could not read the request's body. Its log has the details.`
- **Error**, host side: `Receiving a response from ASP.NET failed.` ASP.NET then takes the client for gone, as
  [responses](responses.md#a-client-that-has-gone) describes.
- **Error**, host side: `Closing the connection for ASP.NET failed.`
- **Error**, .NET Framework side: `Processing a request failed: {e}`.
- **Error**, .NET Framework side: `The response of AppDomain {id} to {path} is not whole, as part of it could not be
  sent: {e}`. See [responses](responses.md#a-response-that-cant-go-out-whole).
- **Error**, .NET Framework side: `Handing the end of a response to the host failed: {e}`. ASP.NET also reports it to
  its health monitoring.
- **Warning**, .NET Framework side: `ASP.NET gets no account for requests without a signed-in user: {e}`. Windows would
  not give ASP.NET the host's account for anonymous requests. See
  [sign-in](sign-in-and-certificates.md#anonymous-requests-impersonation-and-file-permissions).
- **Error**, .NET Framework side: `Changing the thread pool's limits failed: {e}`. See
  [threads](threads.md#the-net-framework-thread-pool).

### When an AppDomain unloads

- **Information**, .NET Framework side: `ASP.NET AppDomain {id} unloading (host {token}): {ShutdownReason}`, ending
  `, immediately` if ASP.NET unloads it at once. `{ShutdownReason}` is ASP.NET's reason for every recycle:
  `ConfigurationChange`, `BinDirChangeOrDirectoryRename`, `UnloadAppDomainCalled` and so on.
- **Error**, .NET Framework side: `Starting to unload ASP.NET AppDomain {id} (host {token}) failed: {e}`,
  `Stopping an ASP.NET AppDomain failed: {e}` or `Releasing the AppDomain failed: {e}`.

### Under `Overlapped` only

[Recycling](recycling.md#overlapped) has what each of these means for the application.

- **Information**, .NET Framework side: `ASP.NET is to unload AppDomain {id} (host {token}): {reason}; it serves until
  another has taken over.`
- **Information**, host side: `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} answered {Url} with
  {Status} in {Elapsed} ms.` One line for each warm-up URL.
- **Information**, host side: `ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} created and warmed up in {Elapsed}
  ms; it takes over from the last, which unloads once its requests have finished.`
- **Information**, host side: `The application for {VirtualPath} at {PhysicalPath} is to be offline, so its ASP.NET
  AppDomain unloads before another is there.` An `App_Offline.htm` has appeared.
- **Warning**, host side: `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} has waited {Seconds} s for its
  turn, and the last one serves until it is there: ASP.NET creates them one at a time, and is still at another
  application's.`
- **Warning**, host side: `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still being created after
  {Seconds} s, and the last one serves until it is there, for {Limit} s at most. Does the application's start-up wait
  for something that one holds?` Then, if it still isn't there: `The new ASP.NET AppDomain for {VirtualPath} at
  {PhysicalPath} is still being created after {Seconds} s, so the last one unloads, as it may hold what the new one
  waits for. Requests wait until that is there.`
- **Warning**, host side: `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still warming up after
  {Seconds} s, and the last one serves until it has. Does it wait for something that one holds?`
- **Warning**, host side: `The application for {VirtualPath} at {PhysicalPath} recycles over and over: ASP.NET was to
  unload {Count} AppDomains in a row within {Settled} s of their taking over, so the next starts in {Seconds} s. Does
  the application's Application_End change its bin, App_Code, App_Browsers or web.config, or delete a folder?`
- **Error**, host side: `A new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} could not take over, so the last
  one goes on serving, as it was; another attempt follows in {Seconds} s.`, or `A new ASP.NET AppDomain for
  {VirtualPath} at {PhysicalPath} could not take over. The last one no longer serves, so the next request creates
  another.` The reason is the entry's exception:
  [troubleshooting](troubleshooting.md#an-overlapped-recycle-never-takes-over) lists them.
- **Error**, .NET Framework side: `The request for {url} that AppDomain {id} was to warm up with failed: {error}`, or
  `Processing a warm-up request failed: {e}`.
- **Warning**, .NET Framework side: `The next AppDomain may not have translations that have changed: {e}`,
  `Objects of App_Code's types from before a change to it may not be readable: {e}`, `What ASP.NET compiles for an
  AppDomain that is to unload is not all kept apart from the next one's: {e}` or `ASP.NET goes on watching the files
  of an AppDomain that is to unload: {e}`. Each says what the next AppDomain may lack.
- **Error**, host side: `Having an ASP.NET AppDomain serve until another has taken over failed, so it unloads.`
- **Error**, .NET Framework side: `Holding off the unloading of an ASP.NET AppDomain failed, so it unloads: {e}`.

### When an integrated application ends

- **Critical**, host side: `The ASP.NET application for {VirtualPath} at {PhysicalPath} is ending, and can't start
  again in this process, so the host is stopping. The log has ASP.NET's reason.` See
  [hosting modes](hosting-modes.md#integrated).
- **Error**, host side: `Stopping the host failed.`
- **Error**, .NET Framework side: `Ending the integrated ASP.NET application failed: {e}`, `A DomainUnload handler of
  the integrated ASP.NET application failed: {e}` or `Calling the DomainUnload handlers of the integrated ASP.NET
  application failed: {e}`.

### When the host stops

- **Information**, host side: `ASP.NET for {VirtualPath} stopped.`
- **Warning**, host side: `ASP.NET for {VirtualPath} did not unload within {Timeout}.` See `ShutdownTimeout` in
  [starting and stopping](starting-and-stopping.md#stopping-the-host).
- **Warning**, host side: `An ASP.NET AppDomain for {VirtualPath} was still being created after {Timeout}; it will
  unload once created.`

### Debug

At Debug the host side adds `No ASP.NET AppDomain for {Path}.`, `The response to {Path} was cut short.`,
`ASP.NET AppDomain for host {Token} retired with {Active} call(s) into it still running.` and
`ASP.NET AppDomain for host {Token} unloaded.` The .NET Framework side adds `Something an AppDomain compiled before it
unloaded stays in Temporary ASP.NET Files: {e}`, and, for an integrated application, `The host had read its .NET
Framework configuration file; ConfigurationManager reads the application's web.config from now on.`

### What to alert on

- Every Error and Critical.
- The two Warnings about threads: requests that wait, and requests that get 503.
- Under `Overlapped`, `could not take over`: the old AppDomain then goes on serving, and nothing else shows that the
  application's new files aren't in use.

ASP.NET's own error pages, tracing and health monitoring work as they do under IIS, beside this log.
