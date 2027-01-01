# Recycling

When an application's files change, ASP.NET recycles it: it replaces the application's AppDomain with a new
one, which starts on the files as they are by then. The `Recycling` option chooses how: `OnChange` does what IIS does,
`Overlapped` keeps the old AppDomain serving until a new one has started and warmed up, and `Never` ignores changes
until the process restarts.

```csharp
using Alethic.AspNetCore.SystemWeb;
// ...
app.MapSystemWeb("/", @"C:\sites\legacy", options => options.Recycling = SystemWebRecycling.Overlapped);
```

`SystemWebRecycling` is in the namespace `Alethic.AspNetCore.SystemWeb`: without that `using`, the line fails to
compile with CS0103. The examples in this chapter are the same on both targets. On .NET 10 the mapping goes after
`builder.Build()`; on .NET Framework, in `Configure`.

| `Recycling` | After a change that recycles the application |
| --- | --- |
| `OnChange`, the default | the AppDomain unloads once its requests have finished, and the next request starts another |
| `Overlapped` | the AppDomain serves until another has started, warmed up and taken over |
| `Never` | nothing, until the process restarts |

## What ASP.NET watches

- **What recycles:** a change to what ASP.NET reads or compiles as the application starts, such as `web.config`,
  `Global.asax`, `bin`, `App_Code` and `App_Browsers`, or a folder of the application deleted.
- **What doesn't:** an edited page. ASP.NET compiles it again, in the same AppDomain.
- **Other causes:** the application calls `HttpRuntime.UnloadAppDomain()`; its
  [`idleTimeout`](web-config.md#hostingenvironment) runs out; or ASP.NET can't initialize it.
- **Which applications:** `Recycling` applies to every application, registered ones included. It is read when
  the application is mapped.

## `OnChange`

ASP.NET recycles the application as under IIS: it unloads the AppDomain once its requests have finished, and the next
request waits while another starts.

- **No request fails.** Requests that come while the next AppDomain starts wait for it.
- **A request that is running** finishes in the old AppDomain.
- **Requests that wait for a thread** ([`MaxConcurrentThreads`](threads.md#maxconcurrentthreads)) go to the new
  AppDomain, which may have as many threads again: a recycle helps an application whose pages all hang. With
  [`ThreadPool`](threads.md#threadpool) the new AppDomain's threads are the same pool's as those the hung pages hold, so
  it helps only as far as the pool has threads to spare.
- **While ASP.NET waits out a series of changes,** as `httpRuntime`'s `waitChangeNotification` tells it to, the old
  AppDomain goes on serving.
- **The new AppDomain has the same app ID,** so ASP.NET uses again what it compiled before
  ([App IDs](starting-and-stopping.md#app-ids)).
- **`fcnMode="Disabled"`** on `httpRuntime` turns watching off, as under IIS. Static files are still served as they are.

## `Overlapped`

```csharp
using Alethic.AspNetCore.SystemWeb;
// ...
app.MapSystemWeb("/", @"C:\sites\legacy", options =>
{
    options.Recycling = SystemWebRecycling.Overlapped;
    options.WarmUpUrls.Add("/products/Default.aspx");
});
```

When ASP.NET is to unload the AppDomain, after a change or because the application called
`HttpRuntime.UnloadAppDomain()`, that one goes on serving. A new one starts beside it, on the files as they are by then,
and gets a request for each of the warm-up URLs: `/`, and those added. Once it has answered them all without an error,
it takes over, and the old one unloads as its last requests finish. So no request waits for the application to start,
and a deployment that doesn't work never serves.

A recycle goes like this, each step logged at Information:

1. ASP.NET decides to unload the AppDomain, and the .NET Framework side says so, with ASP.NET's reason, such as
   `ConfigurationChange`, `BinDirChangeOrDirectoryRename` or `UnloadAppDomainCalled`:

   `ASP.NET is to unload AppDomain {id} (host {token}): {reason}; it serves until another has taken over.`
2. About a second later, a new AppDomain is created, and answers each warm-up URL in turn:

   `The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) answered {Url} with {Status} in
   {Elapsed} ms.`
3. It takes over:

   `ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) created and warmed up in {Elapsed} ms; it takes
   over from the last (host {Last}), which unloads once its requests have finished.`
4. The last one unloads, once its requests have finished:

   `The ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) has unloaded, {Seconds} s after ASP.NET
   began to unload it.`

`{Token}` tells the AppDomains apart: the host's number for each, which the .NET Framework side's lines about the same
AppDomain give too.

### Warm-up URLs

`WarmUpUrls` has `/` to begin with. Its entries are requested in order, and each is one of:

- **a path** that starts with `/`, within the application: `/` is the application's own root, wherever it is mapped.
  The host requests it at `http://localhost`.
- **a whole `http` or `https` URL** of the application's, at or below its root.

An application that goes by its host name, or wants HTTPS, needs whole URLs. `Clear()` the default first:

```csharp
using Alethic.AspNetCore.SystemWeb;
// ...
app.MapSystemWeb("/", @"C:\sites\legacy", options =>
{
    options.Recycling = SystemWebRecycling.Overlapped;
    options.WarmUpUrls.Clear();
    options.WarmUpUrls.Add("https://www.example.com/");
    options.WarmUpUrls.Add("https://www.example.com/products/");
});
```

The mapping refuses an entry it can't use, with an `ArgumentException` for `WarmUpUrls`:

- a URL with a user name in it:

  `The classic ASP.NET application at {VirtualPath} can't warm up with a URL that names a user: its requests carry no
  credentials.`
- anything else that is neither of the two forms above, or that is below one of the `HiddenSegments`:

  `The classic ASP.NET application at {VirtualPath} can't warm up with {url}: that is neither a path, which starts with
  '/', nor an http or https URL of the application's, or is below one of its HiddenSegments.`

The warm-up URLs are checked when the application is mapped, and only under `Overlapped`. Under `OnChange` and `Never`
they are neither checked nor used.

How the host sends them:

- **Straight to the new AppDomain,** not through the server or any middleware, and from `127.0.0.1`.
- **As `GET` over HTTP/1.1,** with these headers. ASP.NET takes the User-Agent for a browser that runs scripts, so pages
  render for the warm-up as they do for a browser.

  ```text
  User-Agent: Mozilla/5.0 (compatible; Alethic.AspNetCore.SystemWeb-WarmUp)
  Accept: */*
  Accept-Language: en
  Accept-Encoding: gzip, deflate
  ```
- **Not cached:** ASP.NET's output cache keeps none of their answers, so no client gets a page made for the warm-up.
- **For a registered application,** at its own root, wherever it is mapped, with the headers it gets with every request
  ([What the application gets](registered-applications.md#what-the-application-gets)).

With no warm-up URLs at all, the new AppDomain takes over before its `Application_Start` has run, and its first request
waits for that.

### What counts as an error

A warm-up request fails if its answer is:

- a status of 500 or above, as for a page or an `Application_Start` that throws;
- an error that `customErrors` or `Application_Error` hides behind another answer;
- a 404 for something the page needs, such as a control, a master page or a file, rather than for the page itself;
- no answer at all, as when the request ends without one.

These do not fail it:

- a 404 for the page itself, or one the application throws as an `HttpException`. As that warms up nothing of the
  application's own, the host logs it as a Warning instead of the line for each URL: `The new ASP.NET AppDomain for
  {VirtualPath} at {PhysicalPath} (host {Token}) answered {Url} with 404 in {Elapsed} ms: it has no such page to warm
  up. Is the URL in WarmUpUrls mistyped?`;
- a response that the page ends with `Response.Close()`;
- an error that the page handles itself, in a `catch`, its `Page_Error` or its `ErrorPage`.

So an application whose pages handle their own errors needs a page that answers 500 when the application doesn't work.

### A page to warm up with

```aspx
<%@ WebHandler Language="C#" Class="WarmUp" %>

using System.Configuration;
using System.IO;
using System.Web;
using System.Web.Compilation;

// Asked for by the warm-up. It touches what the application can't work without, and catches nothing:
// an exception answers 500, and the new copy never serves.
public class WarmUp : IHttpHandler
{
    public bool IsReusable { get { return false; } }

    public void ProcessRequest(HttpContext context)
    {
        // a page that doesn't compile throws
        BuildManager.GetCompiledType("~/Default.aspx");

        // so does a missing setting, or a missing file
        var catalog = ConfigurationManager.AppSettings["catalogFile"];
        if (string.IsNullOrEmpty(catalog))
            throw new ConfigurationErrorsException("The catalogFile setting is missing.");
        File.ReadAllText(context.Server.MapPath(catalog));

        context.Response.ContentType = "text/plain";
        context.Response.Write("ready");
    }
}
```

```csharp
using Alethic.AspNetCore.SystemWeb;
// ...
app.MapSystemWeb("/", @"C:\sites\legacy", options =>
{
    options.Recycling = SystemWebRecycling.Overlapped;
    options.WarmUpUrls.Add("/warmup.ashx");
});
```

Save the handler as `warmup.ashx` in the application's folder, and have it touch what the application can't do without:
compile the pages that matter most, open a connection to each database, read the settings and files it loads. Let
every exception through. ASP.NET compiles the handler itself, as C# 5 unless `web.config` names another compiler.

A warm-up request carries none of the host's [request values](values.md#request-values): none of their functions runs
for it, as the request is the host's own and has no client. So a page to warm up with, and the `Application_Start`
that its first request runs, must work without them. Code that needs to tell a warm-up apart can go by its User-Agent.
The application's [application values](values.md#application-values) are there: the new AppDomain has them before its
first warm-up.

With the `catalogFile` setting missing from a deployment's `web.config`, the new AppDomain answers `/` and then fails at
`/warmup.ashx`, and the old one goes on serving. The log has the handler's exception, from the .NET Framework side:

`The request for /warmup.ashx that AppDomain {id} was to warm up with failed:
System.Configuration.ConfigurationErrorsException: The catalogFile setting is missing.`

and the host's Error, [below](#when-a-new-copy-fails), with this exception:

`It answered http://localhost/warmup.ashx with 500. The log has the error, if ASP.NET reported one.`

### When a new copy fails

A new AppDomain that fails to start, or fails a warm-up request, never serves. The old one goes on as it was, and the
host logs an Error:

`A new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} could not take over, so the last one goes on serving, as it
was; another attempt follows in {Seconds} s.`

Where the old one no longer serves, as [when it goes first](#when-the-old-copy-goes-first), the Error says so instead:

`A new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} could not take over. The last one no longer serves, so the
next request creates another.`

The exception logged with it says why:

| Exception text | Cause |
| --- | --- |
| `It answered {url} with {status}. The log has the error, if ASP.NET reported one.` | A warm-up request failed. Where ASP.NET reported an error, the .NET Framework side's Error has it, as its exception: `The request for {url} that AppDomain {id} was to warm up with failed.` |
| `ASP.NET could not initialize the application. The log has the details.` | `web.config`, `App_Code` or the application's start-up failed. The .NET Framework side's Error has ASP.NET's own, as its exception: `ASP.NET could not initialize the application in AppDomain {id} (host {token}).` |
| `{undone} in a row began to unload as they came up. Does the application's start-up change its bin, App_Code, App_Browsers or web.config, or unload its AppDomain?` | The new AppDomain's start-up recycled it, three times in a row. |
| `An earlier one is still registered under app ID {AppId}.` | An older AppDomain of the application has not gone yet. |
| `The ASP.NET application for {VirtualPath} at {PhysicalPath} is in partial trust, which isn't supported: its AppDomain refuses the library. Its trust level must be Full.` | The deployment set the application to partial trust. The .NET Framework side's Error has the refusal, as its exception: `The ASP.NET AppDomain for {vp} at {pp} (host {token}) is in partial trust, which isn't supported: it refuses the library.` See [web.config settings](web-config.md#trust). |
| `Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed: 0x{hr}. The log has the details.` | ASP.NET could not create the AppDomain. The .NET Framework side's Error has the reason, as its exception: `Creating the ASP.NET AppDomain for {vp} at {pp} failed.` |

The failed AppDomain unloads. Attempts follow after 5 s, then 10, 20 and 40 s, and then every 60 s, until one takes
over. Fix the deployment: the next attempt, at the time the Error gives, takes the fix up. A change while a new
AppDomain warms up starts another, on the files as they are then: the one that was warming up never serves.

### One creation at a time

A process creates one AppDomain at a time, for all its applications
([Mapping an application](mapping.md#several-applications-and-their-order)). So a new copy may wait for another
application's AppDomain to be created first. The old copy serves meanwhile, however long that takes, and after 60 s the
log has a Warning:

`The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} has waited {Seconds} s for its turn, and the last one
serves until it is there: ASP.NET creates them one at a time, and is still at another application's.`

### Two copies side by side

- **Until the takeover, two copies of the application run at once,** each in its own AppDomain. With warm-up URLs, the
  new one's `Application_Start` runs before the old one's `Application_End`.
- **Leave an application that needs something for itself alone at `OnChange`,** a locked file say: the new copy would
  fail, or wait, for as long as the old one holds it.
- **Each copy has `MaxConcurrentThreads` of its own** ([Threads and concurrency](threads.md#maxconcurrentthreads)).

### The old copy

While the new copy starts, the old one serves on files that are no longer its own:

- **It keeps the pages it has compiled,** as they were, with the controls they were compiled with.
- **It reads what it first needs by then as the deployment left it,** a page nobody had asked for say, and compiles that
  against its own code: its `App_Code`, and the `bin` it started with. It reads a folder's own `web.config` again once
  nobody has asked for anything in that folder for a minute (untested).
- **Static files are the new ones** at once.

So have a deployment copy `bin` before the pages: a page copied before `bin` is compiled again in the AppDomain that
serves, against the old `bin`. And don't leave a deployment that doesn't work in place: the old copy serves for as long
as each new one fails, for days if nobody looks. Alert on "could not take over"
([Logging](logging.md#the-messages-by-when-they-appear)).

To ASP.NET, the old copy is shutting down, though it doesn't say so:

- **`HostingEnvironment.ShutdownReason` reads `None`** while it serves, so libraries that stop their background work on
  a shutdown go on with it.
- **What it compiles for itself meanwhile** is not kept in Temporary ASP.NET Files, and is compiled again at the next
  start.
- **ASP.NET doesn't trim its cache** when memory runs low (untested).

### When the old copy goes first

In three cases the old copy unloads before a new one is there, and requests wait for the new one, or get its error:

| Case | What happens | Log |
| --- | --- | --- |
| an `App_Offline.htm` in the application's folder | the application goes offline at once, between attempts too, and requests get the file's content with 503 | Information: `The application for {VirtualPath} at {PhysicalPath} is to be offline, so its ASP.NET AppDomain unloads before another is there.` |
| ASP.NET takes more than 5 minutes to create the new AppDomain, counted from when it begins, not while it waits for its turn | the old copy unloads, as it may hold what the new one waits for | two Warnings, below |
| `optimizeCompilations="true"` on `compilation` in `web.config` | the application recycles as with `OnChange`, as the new copy would get the old one's `App_Code` | the .NET Framework side's Warning, below |

A creation that takes long has a Warning after 60 s. At 5 minutes, a limit that can't be changed, the old copy unloads,
with another:

`The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still being created after {Seconds} s, and the last
one serves until it is there, for {Limit} s at most. Does the application's start-up wait for something that one holds?`

`The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still being created after {Seconds} s, so the last one
unloads, as it may hold what the new one waits for. Requests wait until that is there.`

With `optimizeCompilations`:

`The application in AppDomain {id} recycles as with OnChange, not Overlapped: its web.config turns on compilation's
optimizeCompilations, with which a new AppDomain would get the code of the one still serving.`

A warm-up that takes long doesn't send the old copy first: it serves however long the warm-up takes, with a Warning
after 60 s:

`The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still warming up after {Seconds} s, and the last one
serves until it has. Does it wait for something that one holds?`

### What keeps the two copies apart

The .NET Framework side keeps what each copy compiles and loads apart, so that the new one gets the new code. Where it
can't, it logs a Warning that only `Overlapped` gives, which says what may go wrong, with the reason as its exception:

- translations that have changed may be missing from the new copy:

  `The next AppDomain after ASP.NET AppDomain {id} (host {token}) may not have translations that have changed.`
- objects of `App_Code`'s types from before the change, in session state say, may not be readable:

  `Objects of App_Code's types from before a change to it may not be readable in ASP.NET AppDomain {id} (host
  {token}).`
- what the two copies compile may not all be kept apart:

  `What ASP.NET compiles for ASP.NET AppDomain {id} (host {token}), which is to unload, is not all kept apart from the
  next AppDomain's.`
- the old copy may go on watching its files:

  `ASP.NET goes on watching the files of ASP.NET AppDomain {id} (host {token}), which is to unload.`

After one of them, check the application once the new copy has taken over.

### A copy with nothing to serve

In these cases the AppDomain just unloads, as under `OnChange`, with no new one started beside it, and the next request
starts another:

- after an `idleTimeout` in `web.config`;
- when ASP.NET can't initialize the application;
- when its `Application_Start` calls `HttpRuntime.UnloadAppDomain()`, as one that can't do without what failed may.

### Recycling over and over

An `Application_End` that changes what ASP.NET watches, `bin` say, has each new copy recycle in its turn. Once ASP.NET
has decided to unload three copies in a row within a minute of their taking over, each next copy waits longer to
start, up to a minute, and the log has a Warning:

`The application for {VirtualPath} at {PhysicalPath} recycles over and over: ASP.NET was to unload {Count} AppDomains in
a row within {Settled} s of their taking over, so the next starts in {Seconds} s. Does the application's Application_End
change its bin, App_Code, App_Browsers or web.config, or delete a folder?`

### Stopping

Stopping the host ends a recycle under way: every AppDomain of the application unloads, and no attempt follows
([Stopping the host](starting-and-stopping.md#stopping-the-host)).

## `Never`

```csharp
using Alethic.AspNetCore.SystemWeb;
// ...
app.MapSystemWeb("/", @"C:\sites\legacy", options => options.Recycling = SystemWebRecycling.Never);
```

This is for an application whose files change only while the process is stopped, as when a deployment replaces the
whole service. ASP.NET watches none of its files once it has started, whatever `fcnMode` says, and the .NET Framework
side's line for each AppDomain says so:

`ASP.NET AppDomain {id} up for {vpath} (host {token}); it ignores changes to its files`

- **A change while the application starts** has it start over, on the files as they are then.
- **What ASP.NET has read or compiled stays as it was** until the process restarts: the application's `web.config`,
  `bin` and pages.
- **So does what the application keeps until a file changes:** what it has in ASP.NET's cache, or in a `MemoryCache`
  with a `HostFileChangeMonitor` (untested). A `FileSystemWatcher` of its own still works (untested).
- **ASP.NET reads what it first needs later as it is by then:** the pages of a folder nobody has asked for yet, say. It
  reads a folder's own `web.config` again once nobody has asked for anything in that folder for a minute (untested).
- **So a deployment over a running application leaves it half old and half new.** Stop the process, replace the files,
  and start it again.
- **Static files are served as they are.** A change to who may read one counts once nobody has asked for that file for
  a minute (untested).
- **`App_Offline.htm` doesn't take the application offline,** unless it is there at the application's first request.
  ASP.NET then answers with the file's content and 503, and ends the application about 10 s later. The next request
  starts it again, and ASP.NET looks for the file again.
- **The application can still end:** when ASP.NET can't initialize it, when it calls `HttpRuntime.UnloadAppDomain()`, or
  after an `idleTimeout`. It then starts again at its next request, on the files as they are by then.
- **An `Application_Start` that throws doesn't end it.** ASP.NET's classic pipeline runs it once, answers that request
  with the error, and the next ones from the application as far as it got. An application that can't do without what
  failed can call `HttpRuntime.UnloadAppDomain()` there.
- **Pages compiled again don't end it,** as they can with files watched, after `numRecompilesBeforeAppRestart`
  recompilations.

## `App_Offline.htm` in each mode

| `Recycling` | What an `App_Offline.htm` in the application's folder does |
| --- | --- |
| `OnChange` | as under IIS: ASP.NET unloads the AppDomain, and the next answers every request with the file's content and 503 until the file goes; then the application recycles again |
| `Overlapped` | the application goes offline at once, between attempts too: its AppDomain unloads before another is there, and the next answers with the file's content and 503 until the file goes; then the application recycles again |
| `Never` | nothing, unless the file is there at the application's first request: then ASP.NET answers with the file's content and 503, ends the application about 10 s later, and the next request starts it again |

ASP.NET looks for the file only in an application that it could initialize. With an `App_Code` that doesn't compile, or
a `web.config` that doesn't parse, as partway through a deployment that copies them, requests get what they would
[without the file](starting-and-stopping.md#a-broken-application-after-start), until that is put right.

## What a recycle loses

- **What the AppDomain held in memory goes with it,** as with any AppDomain that unloads: in-process session state,
  ASP.NET's cache, `Application` state and static fields.
- **Under `Overlapped`,** the loss comes at the takeover, not at the change.
- **Not covered:** out-of-process session state, with a state server or SQL Server.

## Recycling on demand

The host has no API to recycle an application, or to ask whether one is up. The application can recycle itself with
`HttpRuntime.UnloadAppDomain()`, whatever its `Recycling`. Under `OnChange` and `Overlapped`, a change to its
`web.config` recycles it too. Under `OnChange` and `Never`, the AppDomain then unloads once its requests have finished,
and the next request starts another; under `Overlapped`, another starts, warms up and takes over, as after any change.
There is no recycling by time or by memory, as IIS's application pools have.

A page for administrators that recycles the application on a postback, `admin\Recycle.aspx`:

```aspx
<%@ Page Language="C#" %>
<script runat="server">
    protected void Recycle_Click(object sender, EventArgs e)
    {
        HttpRuntime.UnloadAppDomain();
        Result.Text = "The application recycles once this request has finished.";
    }
</script>
<!DOCTYPE html>
<html>
<head runat="server"><title>Recycle</title></head>
<body>
    <form runat="server">
        <p>AppDomain <%= AppDomain.CurrentDomain.Id %>, signed in as <%= Server.HtmlEncode(User.Identity.Name) %>.</p>
        <p><asp:Button ID="Recycle" runat="server" Text="Recycle" OnClick="Recycle_Click" /></p>
        <p><asp:Label ID="Result" runat="server" /></p>
    </form>
</body>
</html>
```

And in the application's `web.config`, a rule that lets only administrators into the folder:

```xml
<configuration>
    <location path="admin">
        <system.web>
            <authorization>
                <allow roles="Administrators" />
                <deny users="*" />
            </authorization>
        </system.web>
    </location>
</configuration>
```

Name the role, or the users, that your application's administrators have. ASP.NET checks the rule against the user
that the application's sign-in has set, by its own forms authentication or by Windows sign-in through the host
([Windows sign-in and client certificates](sign-in-and-certificates.md)). Anyone else gets 401 from ASP.NET, which forms
authentication turns into a redirect to its login page. After the postback, the AppDomain number on the page
changes: at the next request under `OnChange`, and once the new copy has taken over under `Overlapped`.

Such a page needs a thread to run on, like any request. When the application's pages all hang and hold every thread it
may have ([`MaxConcurrentThreads`](threads.md#maxconcurrentthreads)), the page waits with the rest. Then change the
application's `web.config` instead, under `OnChange` or `Overlapped`, or restart the host, under `Never`. With
[`ThreadPool`](threads.md#threadpool), the pages that hang hold the thread pool's threads, which this page and the next
AppDomain's requests need too: a recycle then helps only as far as the pool has threads to spare.

## Choosing

| | `OnChange` | `Overlapped` | `Never` |
| --- | --- | --- | --- |
| After a change | the AppDomain unloads once its requests have finished, and the next request starts another | a new AppDomain starts beside the old one, warms up and takes over | nothing, until the process restarts |
| Requests wait | while the new AppDomain starts | not at all, except in the three cases where [the old copy goes first](#when-the-old-copy-goes-first) | not at all |
| A deployment while it runs | is served from the next request on, working or not | serves once it works; until then the old copy serves, and the log says why | leaves the application half old and half new: stop the host first |
| AppDomains while it recycles | one | two, for a while | one |
| Use it when | you want IIS's behaviour | the application must not pause, and two copies of it may run at once | files change only while the host is stopped |

[Deployment](deployment.md#updating-a-running-application) says how to update a running application in each mode, and
[Troubleshooting](troubleshooting.md#an-overlapped-recycle-never-takes-over) what to do when an overlapped recycle never
takes over.
