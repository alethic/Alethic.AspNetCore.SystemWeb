using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// The threads applications run on. Not beside other tests, which would take their time too.
/// </summary>
[Collection(typeof(SerialCollection))]
public sealed class ThreadTests
{

    /// <summary>
    /// The thread pool that the host's server runs on, as the log names it.
    /// </summary>
#if NET
    const string Pool = ".NET 10's thread pool";
#else
    const string Pool = "the .NET Framework thread pool";
#endif

    /// <summary>
    /// On a dedicated thread, unless it is to run on the thread pool: then on the very thread that brings it the request, which
    /// a page on .NET Framework sees as a thread pool thread, as under IIS, and on .NET 10 doesn't, as that pool is .NET 10's.
    /// </summary>
    [Theory]
    [InlineData(SystemWebThreads.Dedicated)]
    [InlineData(SystemWebThreads.ThreadPool)]
    public async Task ApplicationRunsOnTheThreadsItIsGiven(SystemWebThreads threads)
    {
        var threadOfTheHost = 0;
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use((context, next) =>
            {
                threadOfTheHost = GetCurrentThreadId();
                return next();
            });
            app.MapSystemWeb("/", site, options => options.Threads = threads);
        });

        // the second, which finds an AppDomain and waits for nothing: what has waited goes on on a thread of the pool's
        await host.Client.GetStringAsync("/Thread.ashx");
        var text = await host.Client.GetStringAsync("/Thread.ashx");
        var onPool = threads == SystemWebThreads.ThreadPool;
        Assert.Equal(onPool, threadOfTheHost.ToString(CultureInfo.InvariantCulture) == Lines.Get(text, "thread"));
#if NET
        // .NET Framework's pool, which has none of .NET 10's
        Assert.Equal("False", Lines.Get(text, "isThreadPoolThread"));
#else
        Assert.Equal(onPool ? "True" : "False", Lines.Get(text, "isThreadPoolThread"));
#endif
    }

    /// <summary>
    /// And the log says which, once ASP.NET has come up for the application.
    /// </summary>
    [Theory]
    [InlineData(SystemWebThreads.Dedicated, "runs its requests on dedicated threads, 7 at most at once in an AppDomain.")]
    [InlineData(SystemWebThreads.ThreadPool, "runs its requests on " + Pool + ", 7 at most at once in an AppDomain. The pool starts ")]
    public async Task LogSaysWhichThreadsRunTheRequests(SystemWebThreads threads, string says)
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            options.Threads = threads;
            options.MaxConcurrentThreads = 7;
        });

        Assert.Single(host.Log.Entries, entry => entry.StartsWith("Information ", StringComparison.Ordinal) && entry.Contains(says));
        Assert.DoesNotContain(host.Log.Entries, entry => entry.Contains(" runs its requests on ") && !entry.Contains(says));
    }

    [Fact]
    public void ThreadsAreDedicatedOrThePools()
    {
        var options = new SystemWebApplicationOptions();
        Assert.Equal(SystemWebThreads.Dedicated, options.Threads);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.Threads = (SystemWebThreads)2);
        Assert.Equal(SystemWebThreads.Dedicated, options.Threads);
    }

    /// <summary>
    /// The thread pool resets its threads, so an application that changes its thread finds the next as new under IIS. A thread
    /// takes only one name, one in the foreground would keep the process from ending, and one that still impersonates
    /// somebody would have the next request run as them.
    /// </summary>
    [Fact]
    public async Task ThreadIsAsNewForTheNextRequest()
    {
        await using var host = await SiteHost.StartAsync();

        var first = Lines.Get(await host.Client.GetStringAsync("/Thread.ashx?change=1"), "state");
        Assert.StartsWith("no name, Normal, background, ", first);

        // one after the other, most run on the same thread
        for (var i = 0; i < 10; i++)
        {
            var text = await host.Client.GetStringAsync($"/Thread.ashx?change={i % 2 + 1}");
            Assert.Equal(first, Lines.Get(text, "state"));
            Assert.Equal("nothing", Lines.Get(text, "context"));
        }
    }

    /// <summary>
    /// ASP.NET puts back a culture that a page sets, but not one that the application's <c>Init</c> sets as ASP.NET makes it
    /// an <c>HttpApplication</c> for a request. Under IIS the thread pool resets it; here the call puts it back, and the
    /// thread's comparison before and after the call would see it otherwise, on .NET 10 by Windows' locale for the thread.
    /// </summary>
    [Fact]
    public async Task CultureThatTheApplicationsInitSetsStaysWithItsRequest()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            File.WriteAllText(Path.Combine(site, "Global.asax"), """
                <%@ Application Language="C#" %>
                <script runat="server">
                    public override void Init()
                    {
                        base.Init();
                        System.Threading.Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("fo-FO");
                        System.Threading.Thread.CurrentThread.CurrentUICulture = new System.Globalization.CultureInfo("fo-FO");
                    }
                </script>
                """);
            app.MapSystemWeb("/", site);
        });

        // the first makes the HttpApplication that the others, one after the other, have again
        var first = await host.Client.GetStringAsync("/Thread.ashx");
        Assert.EndsWith(", fo-FO", Lines.Get(first, "state"));
        await CheckLaterRequestsAsync(host, first, text => Assert.DoesNotContain("fo-FO", Lines.Get(text, "state")));
    }

    /// <summary>
    /// A thread with no culture of its own has its AppDomain's default, which an application may set as it starts. ASP.NET has
    /// the thread that runs <c>Application_Start</c> keep the culture it had before, as it puts back the culture it read; the
    /// call puts back none, so that the thread has the default again for the next request.
    /// </summary>
    [Fact]
    public async Task DefaultCultureThatTheApplicationSetsIsTheNextRequestsOnEveryThread()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            File.WriteAllText(Path.Combine(site, "Global.asax"), """
                <%@ Application Language="C#" %>
                <script runat="server">
                    void Application_Start()
                    {
                        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = new System.Globalization.CultureInfo("fo-FO");
                    }
                </script>
                """);
            app.MapSystemWeb("/", site);
        });

        var first = await host.Client.GetStringAsync("/Thread.ashx");
        Assert.DoesNotContain("fo-FO", Lines.Get(first, "state"));
        await CheckLaterRequestsAsync(host, first, text => Assert.EndsWith(", fo-FO", Lines.Get(text, "state")));
    }

    /// <summary>
    /// Has <paramref name="check"/> look at the answers to requests for <c>/Thread.ashx</c> one after the other, five at least
    /// and until one comes from the thread <paramref name="first"/> came from, as most do: what a request leaves of its thread
    /// shows in the next one there.
    /// </summary>
    static async Task CheckLaterRequestsAsync(SiteHost host, string first, Action<string> check)
    {
        var thread = Lines.Get(first, "thread");
        var same = false;
        for (var i = 0; i < 100 && (i < 5 || !same); i++)
        {
            var text = await host.Client.GetStringAsync("/Thread.ashx");
            check(text);
            same |= Lines.Get(text, "thread") == thread;
        }

        Assert.True(same, "No later request ran on the first one's thread.");
    }

    /// <summary>
    /// Start-up code changes nothing for good either, on one of those threads or, as the pipeline is built, on the host's own.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThreadIsAsItWasAfterTheApplicationsStartUpCode(bool immediately)
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            Directory.CreateDirectory(Path.Combine(site, "App_Code"));
            File.WriteAllText(Path.Combine(site, "App_Code", "Start.cs"), @"
using System.Threading;

public static class Start
{
    public static readonly Thread Thread = Thread.CurrentThread;
    public static readonly string Before = GetState();
    public static readonly bool IsThreadPoolThread = Thread.IsThreadPoolThread;

    public static void AppInitialize()
    {
        if (Thread.Name == null)
            Thread.Name = ""start-up"";
        Thread.Priority = ThreadPriority.BelowNormal;
        Thread.IsBackground = !Thread.IsBackground;
    }

    public static string GetState()
    {
        return (Thread.Name ?? ""no name"") + "", "" + Thread.Priority + "", "" + (Thread.IsBackground ? ""background"" : ""foreground"");
    }
}");
            File.WriteAllText(Path.Combine(site, "Start.ashx"), @"<%@ WebHandler Language=""C#"" Class=""StartHandler"" %>
public class StartHandler : System.Web.IHttpHandler
{
    public bool IsReusable { get { return true; } }

    public void ProcessRequest(System.Web.HttpContext context)
    {
        context.Response.Write(""before: "" + Start.Before + ""\nnow: "" + Start.GetState() + ""\nisThreadPoolThread: "" + Start.IsThreadPoolThread + ""\n"");
    }
}");
            app.MapSystemWeb("/", site, options => options.StartImmediately = immediately);
        });

        var text = await host.Client.GetStringAsync("/Start.ashx");
        Assert.Equal(Lines.Get(text, "before"), Lines.Get(text, "now"));
        if (!immediately)
            Assert.Equal("False", Lines.Get(text, "isThreadPoolThread"));
    }

    /// <summary>
    /// A host may have pages run as somebody, as its middleware does. The application itself starts as the host all the
    /// same, whoever's request is the first.
    /// </summary>
    [Fact]
    public async Task PageRunsAsWhomTheHostImpersonates()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            Directory.CreateDirectory(Path.Combine(site, "App_Code"));
            File.WriteAllText(Path.Combine(site, "App_Code", "Start.cs"), @"
public static class Start
{
    public static string As;

    public static void AppInitialize()
    {
        As = System.Security.Principal.WindowsIdentity.GetCurrent(true) == null ? ""the host"" : ""somebody"";
    }
}");
            File.WriteAllText(Path.Combine(site, "Start.ashx"), @"<%@ WebHandler Language=""C#"" Class=""StartHandler"" %>
public class StartHandler : System.Web.IHttpHandler
{
    public bool IsReusable { get { return true; } }

    public void ProcessRequest(System.Web.HttpContext context)
    {
        context.Response.Write(""started as: "" + Start.As + ""\n"");
    }
}");
            app.Use(async (context, next) =>
            {
                if (context.Request.Query.ContainsKey("as"))
                {
                    // itself, as tests have no other to be
                    using var identity = WindowsIdentity.GetCurrent();
#if NET
                    await WindowsIdentity.RunImpersonatedAsync(identity.AccessToken, () => next());
#else
                    using (identity.Impersonate())
                        await next();
#endif
                }
                else
                {
                    await next();
                }
            });
            app.MapSystemWeb("/", site, options => options.StartImmediately = false);
        });

        Assert.EndsWith(", impersonating", Lines.Get(await host.Client.GetStringAsync("/Thread.ashx?as=1"), "state"));
        Assert.Equal("the host", Lines.Get(await host.Client.GetStringAsync("/Start.ashx"), "started as"));

        // a page that stops it, and one that has others be impersonated, change nothing for the next
        for (var i = 0; i < 4; i++)
        {
            Assert.EndsWith(", impersonating", Lines.Get(await host.Client.GetStringAsync($"/Thread.ashx?as=1&change={i % 2 + 1}"), "state"));
            Assert.DoesNotContain("impersonating", Lines.Get(await host.Client.GetStringAsync("/Thread.ashx"), "state"));
        }
    }

    /// <summary>
    /// But only on the request's thread. The call into the application's AppDomain keeps the thread's token, but not the
    /// execution context in which the host impersonates: in a task of the page's own, and after an <c>await</c> that goes
    /// on on another thread, the page runs as the host.
    /// </summary>
    [Fact]
    public async Task PageRunsAsWhomTheHostImpersonatesOnlyOnTheRequestsThread()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            File.WriteAllText(Path.Combine(site, "As.ashx"), @"<%@ WebHandler Language=""C#"" Class=""AsHandler"" %>
public class AsHandler : System.Web.HttpTaskAsyncHandler
{
    static string As()
    {
        return System.Security.Principal.WindowsIdentity.GetCurrent(true) == null ? ""the host"" : ""somebody"";
    }

    public override async System.Threading.Tasks.Task ProcessRequestAsync(System.Web.HttpContext context)
    {
        string before = As();
        string task = await System.Threading.Tasks.Task.Run(() => As());

        // posted to ASP.NET's context whatever the task was, so the rest goes on on a thread of the pool
        await System.Threading.Tasks.Task.Yield();
        context.Response.Write(""before: "" + before + ""\ntask: "" + task + ""\nafter: "" + As() + ""\n"");
    }
}");
            app.Use(async (context, next) =>
            {
                // itself, as tests have no other to be
                using var identity = WindowsIdentity.GetCurrent();
#if NET
                await WindowsIdentity.RunImpersonatedAsync(identity.AccessToken, () => next());
#else
                using (identity.Impersonate())
                    await next();
#endif
            });
            app.MapSystemWeb("/", site);
        });

        for (var i = 0; i < 3; i++)
        {
            var text = await host.Client.GetStringAsync("/As.ashx");
            Assert.Equal("somebody", Lines.Get(text, "before"));
            Assert.Equal("the host", Lines.Get(text, "task"));
            Assert.Equal("the host", Lines.Get(text, "after"));
        }
    }

#if !NET

    /// <summary>
    /// What the host's middleware puts in the logical call context stays in the host's AppDomain, though the call into the
    /// application's is made in the request's context. Nor does the application's start-up code have it, though a request
    /// starts the application, and ASP.NET creates the AppDomain through a call that would take it along. On .NET 10 the
    /// application runs in another runtime, which has no part of it.
    /// </summary>
    [Fact]
    public async Task WhatTheHostPutsInTheLogicalCallContextReachesNoApplicationCode()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            Directory.CreateDirectory(Path.Combine(site, "App_Code"));
            File.WriteAllText(Path.Combine(site, "App_Code", "Start.cs"), @"
public static class Start
{
    public static object FromHost;

    public static void AppInitialize()
    {
        FromHost = System.Runtime.Remoting.Messaging.CallContext.LogicalGetData(""host"");
    }
}");
            File.WriteAllText(Path.Combine(site, "Start.ashx"), @"<%@ WebHandler Language=""C#"" Class=""StartHandler"" %>
public class StartHandler : System.Web.IHttpHandler
{
    public bool IsReusable { get { return true; } }

    public void ProcessRequest(System.Web.HttpContext context)
    {
        context.Response.Write(""fromHost: "" + Start.FromHost + ""\n"");
    }
}");
            app.Use((context, next) =>
            {
                System.Runtime.Remoting.Messaging.CallContext.LogicalSetData("host", context.Request.Path.Value);
                return next();
            });
            app.MapSystemWeb("/", site, options => options.StartImmediately = false);
        });

        for (var i = 0; i < 3; i++)
            Assert.Equal("", Lines.Get(await host.Client.GetStringAsync($"/Thread.ashx/{i}"), "fromHost"));
        Assert.Equal("", Lines.Get(await host.Client.GetStringAsync("/Start.ashx"), "fromHost"));
    }

#endif

    /// <summary>
    /// ASP.NET cancels only the aborts it makes itself, as <c>Response.End()</c> does. Any other would go on through whatever
    /// called the application: the host, on .NET Framework.
    /// </summary>
    [Fact]
    public async Task AbortOfTheApplicationsOwnEndsWithIt()
    {
        LogCapture log;
        await using (var host = await SiteHost.StartAsync())
        {
            log = host.Log;

            // each time the thread has a moment to finish after it has sent the response
            var before = Lines.Get(await host.Client.GetStringAsync("/Thread.ashx"), "thread");
            await Task.Delay(500);
            using var response = await host.Client.GetAsync("/Thread.ashx?abort=1");
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Contains("Thread was being aborted", await response.Content.ReadAsStringAsync());

            // the thread too goes on, and serves the next: of the dedicated threads, the one that idled least. The pool may
            // take any of its own
            await Task.Delay(500);
            var next = Lines.Get(await host.Client.GetStringAsync("/Thread.ashx"), "thread");
            if (Suite.Threads == SystemWebThreads.Dedicated)
                Assert.Equal(before, next);
        }

        Assert.DoesNotContain(log.Entries, entry => entry.Contains("unhandled exception") || entry.Contains("ended abnormally"));

        // a Warning, without the stack, which would show only ASP.NET's own frames: some applications end their responses so
        Assert.Contains(LogCapture.EntriesFor(log.AppId), entry => entry.StartsWith("Warning ", StringComparison.Ordinal) && entry.Contains("A thread abort ended the request to /Thread.ashx in ASP.NET AppDomain ") && !entry.Contains(" at System."));
    }

    /// <summary>
    /// One that comes once the request has ended, from a thread that watches over it say, is for no other request. Under IIS
    /// the thread's next one bears it. Nor is an interrupt, which would have the thread's next wait throw.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbortThatComesTooLateCostsNoOtherRequest(bool interrupt)
    {
        SkipLateAbortOfAPoolThread();
        var what = interrupt ? "interrupts" : "aborts";
        var ended = 0;
        LogCapture log;
        await using (var host = await SiteHost.StartAsync((app, site) =>
        {
            // the request has ended here, as its thread has returned from it by then. A moment after the response is no sign
            // of that: under load, ASP.NET may still run the page then, and the abort is that request's own
            app.Use(async (context, next) =>
            {
                await next();
                if (context.Request.Query.ContainsKey("watch"))
                    Interlocked.Increment(ref ended);
            });
            app.MapSystemWeb("/", site);
        }))
        {
            log = host.Log;
            for (var i = 0; i < 3; i++)
            {
                var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "systemweb-tests", Guid.NewGuid().ToString("N"))).FullName;
                try
                {
                    var watched = await host.Client.GetStringAsync($"/Thread.ashx?watch={Uri.EscapeDataString(folder)}&interrupt={(interrupt ? 1 : 0)}");
                    await WaitForAsync(() => Volatile.Read(ref ended), i + 1, "requests ended");
                    File.WriteAllText(Path.Combine(folder, "go"), "");

                    // the next requests go once the application has asked for the abort or the interrupt, before Thread.Abort
                    // returns: one asked for once the thread has taken the next request is that request's, as under IIS
                    await WaitForAsync(() => Directory.GetFiles(folder, "asked-*").Length, 1, $"{what} asked for");
                    for (var j = 0; j < 3; j++)
                    {
                        var text = await SoonAsync(host.Client.GetStringAsync("/Thread.ashx?task=1"));
                        Assert.Equal("done", Lines.Get(text, "task"));
#if NET
                        // the thread that idled least takes the next request, so here the one interrupted, which runs it: an
                        // interrupt that came out into the host instead would have had it go to a new thread, unseen
                        if (interrupt && j == 0)
                            Assert.Equal(Lines.Get(watched, "thread"), Lines.Get(text, "thread"));
#endif
                    }

                    // Thread.Abort returns once the abort has begun, or the thread has ended. On .NET 10 the thread waits
                    // outside the .NET Framework runtime, so the abort begins only as the thread calls in again, for the next
                    // request here, or else the thread ends, once it has idled 20 seconds. So the test waits for Thread.Abort
                    // only after the next requests, and for longer than those 20 seconds: to see it return, and leave no
                    // aborter waiting as the host stops
                    await WaitForAsync(() => Directory.GetFiles(folder, "returned-*").Length, 1, $"{what} returned", 60);
                }
                finally
                {
                    SiteHost.Delete(folder);
                }
            }
        }

        Assert.DoesNotContain(log.Entries, entry => entry.StartsWith("Error"));

        // each is said at Debug: one cancelled as the thread calls in again; or one that ended the thread as it waited for its
        // next request in the .NET Framework runtime, which is said for no host in particular
        var cancelled = log.Records.Any(r => r.EventId.Id == 431 && r.Level == LogLevel.Debug && r.Message.Contains($" with an {(interrupt ? "interrupt" : "abort")} still pending from before this request;"));
#if NET
        // an interrupt waits for the thread's next call; an abort begins as the thread calls in, before the library can cancel
        // it, and the request is tried again
        if (interrupt)
            Assert.True(cancelled, "No line says the interrupt was cancelled.");
#else
        var endedThread = LogCapture.EntriesOfEveryHost($"Debug Alethic.AspNetCore.SystemWeb.Threads: One of the threads that run ASP.NET's requests ended by a thread {(interrupt ? "interrupt" : "abort")}, ").Length > 0;
        Assert.True(cancelled || endedThread, $"No line says what became of the {what}.");
#endif
    }

    /// <summary>
    /// And whenever one comes, as a request ends say, or another begins, each gets an answer, or its connection breaks off.
    /// </summary>
    [Fact]
    public async Task NoRequestIsLostOverAnAbort()
    {
        SkipLateAbortOfAPoolThread();
        await using var host = await SiteHost.StartAsync();

        // such an abort may come anywhere in the library's own code too, even between a header's name and its value, so that
        // handing over the end of that response fails
        host.Log.Expect(" to /Thread.ashx to the host failed.");
        await host.Client.GetStringAsync("/Thread.ashx");
        var answered = 0;
        var stopwatch = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async loop =>
        {
            for (var i = 0; stopwatch.Elapsed < TimeSpan.FromSeconds(5); i++)
            {
                try
                {
                    using var response = await SoonAsync(host.Client.GetAsync(loop % 2 == 0 ? $"/Thread.ashx?late={i % 3}" : "/Thread.ashx?task=1"));
                    if (response.StatusCode == HttpStatusCode.OK)
                        Interlocked.Increment(ref answered);
                }
                catch (HttpRequestException)
                {

                }
            }
        }));

        Assert.True(answered > 100, $"Only {answered} requests were answered.");
        await Task.Delay(200);
        Assert.Equal("done", Lines.Get(await SoonAsync(host.Client.GetStringAsync("/Thread.ashx?task=1")), "task"));
    }

    /// <summary>
    /// For each AppDomain it creates, ASP.NET sets how many threads the thread pool starts without delay to one per processor,
    /// worker threads and I/O threads alike, for the whole process, also for the server on .NET Framework.
    /// </summary>
    [Fact]
    public async Task MinimumOfThreadsStaysAsAnotherApplicationStarts()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.MapSystemWeb("/other", site, options => options.StartImmediately = false);
            app.MapSystemWeb("/", site);
        });

        var minimum = (Environment.ProcessorCount * 3).ToString(CultureInfo.InvariantCulture);
        var before = await host.Client.GetStringAsync($"/Thread.ashx?min={minimum}&minPorts={minimum}");
        try
        {
            await host.Client.GetStringAsync("/other/Ping.ashx");
            var text = await host.Client.GetStringAsync("/Thread.ashx");
            Assert.Equal(minimum, Lines.Get(text, "minThreads"));
            Assert.Equal(minimum, Lines.Get(text, "minPorts"));
        }
        finally
        {
            await host.Client.GetStringAsync($"/Thread.ashx?min={Lines.Get(before, "minThreads")}&minPorts={Lines.Get(before, "minPorts")}");
        }
    }

    [Fact]
    public async Task RequestsThatWaitForAnAppDomainHoldUpNothingElse()
    {
        var arrived = 0;
        SlowStart start = null!;
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            start = new SlowStart(site);
            app.Map("/core", core => core.Run(context => context.Response.WriteAsync("core")));
            app.Use((context, next) =>
            {
                Interlocked.Increment(ref arrived);
                return next();
            });
            app.MapSystemWeb("/", site, options => options.StartImmediately = false);
        });

        // many more than the thread pool has threads without delay
        var count = Environment.ProcessorCount * 4;
        var waiting = Enumerable.Range(0, count).Select(_ => host.Client.GetAsync("/Ping.ashx")).ToArray();
        var core = AskAsync(host.Client.BaseAddress!, "/core", () => Volatile.Read(ref arrived) >= count);
        try
        {
            Assert.EndsWith("core", await core);
            Assert.Equal(count, Volatile.Read(ref arrived));
        }
        finally
        {
            await start.GoAsync(waiting);
        }

        foreach (var request in waiting)
            Assert.Equal(HttpStatusCode.OK, (await request).StatusCode);
    }

    /// <summary>
    /// As every request of a busy one then finds no AppDomain, until it is fixed.
    /// </summary>
    [Fact]
    public async Task RequestsTakeNoThreadWhileTheSiteIsBroken()
    {
        await using var host = await SiteHost.StartAsync();
        host.Log.Expect("ASP.NET could not initialize the application in AppDomain ");
        var config = Path.Combine(host.SitePath, "web.config");
        File.WriteAllText(config, File.ReadAllText(config).Replace("</system.web>", ""));

        // ASP.NET answers one request with the error, and unloads that AppDomain; then there is no other for a while
        for (var stopwatch = Stopwatch.StartNew(); await GetStatusAsync() != HttpStatusCode.ServiceUnavailable; await Task.Delay(50))
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), "The site still answers.");

        var before = Process.GetCurrentProcess().Threads.Count;
        for (var i = 0; i < 300; i++)
            Assert.True(await GetStatusAsync() is HttpStatusCode.ServiceUnavailable or HttpStatusCode.InternalServerError);

        var after = Process.GetCurrentProcess().Threads.Count;
        Assert.True(after - before < 50, $"The process had {before} threads before 300 requests, and {after} after them.");

        async Task<HttpStatusCode> GetStatusAsync()
        {
            using var response = await host.Client.GetAsync("/Ping.ashx");
            return response.StatusCode;
        }
    }

    /// <summary>
    /// Neither the server, nor pages that wait for a task of their own, which the thread pool runs; and not while ASP.NET sets
    /// that pool's limits anew for another application.
    /// </summary>
    [Fact]
    public async Task PagesThatWaitHoldUpNothingElse()
    {
        var other = SiteHost.CopySite();
        try
        {
            var start = new SlowStart(other);
            using var pages = new WaitingPages();
            await using var host = await SiteHost.StartAsync((app, site) =>
            {
                app.Map("/core", core => core.Run(context => context.Response.WriteAsync("core")));
                app.MapSystemWeb("/other", other, options => options.StartImmediately = false);
                app.MapSystemWeb("/", site);
            });

            // more than ASP.NET's classic pipeline runs at once by itself: 24 per processor, from the same computer
            var count = Environment.ProcessorCount * 25;
            using var minimum = PoolMinimum.ForPagesThatBlock(count + Environment.ProcessorCount * 4);
            var waiting = Enumerable.Range(0, count).Select(_ => host.Client.GetAsync(pages.Url)).ToList();
            try
            {
                await WaitForAsync(() => pages.Count, count, "pages ran at once");
                Assert.Equal("core", await SoonAsync(host.Client.GetStringAsync("/core")));

                waiting.Add(host.Client.GetAsync("/other/Ping.ashx"));
                await WaitForAsync(() => start.HasBegun ? 1 : 0, 1, "applications began to start");
                var others = Enumerable.Range(0, Environment.ProcessorCount * 4).Select(_ => host.Client.GetStringAsync("/Thread.ashx?task=1")).ToArray();
                foreach (var request in others)
                    Assert.Equal("done", Lines.Get(await SoonAsync(request), "task"));
            }
            finally
            {
                await start.GoAsync();
                await pages.GoAsync(waiting.ToArray());
            }

            foreach (var request in waiting)
                Assert.Equal(HttpStatusCode.OK, (await request).StatusCode);
        }
        finally
        {
            SiteHost.Delete(other);
        }
    }

    /// <summary>
    /// ASP.NET's own queue has requests wait while the thread pool has few threads left, as they would hold them under IIS.
    /// Those that run here don't, nor do those a new AppDomain warms up with. Of those the queue would let only the first by,
    /// as ASP.NET sets it up while it serves that one. The queue goes by the most threads the pool may have, which is
    /// ASP.NET's 100 per processor here, as the test sees to.
    /// </summary>
    [Fact]
    public async Task RequestsDoNotWaitForTheThreadPool()
    {
        using var pages = new WaitingPages();
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            options.Recycling = SystemWebRecycling.Overlapped;
            options.WarmUpUrls.Add("/Ping.ashx");
        });

        // enough for that queue, and the pool may have more at once, as the server of a .NET Framework host needs some
        var held = Environment.ProcessorCount * 26;
        var before = Lines.Get(await host.Client.GetStringAsync($"/Thread.ashx?min={held * 2}"), "minThreads");
#if !NET
        ThreadPool.GetMaxThreads(out var most, out var mostPorts);
#endif
        try
        {
#if !NET
            // the pool is the test's too, and once an application of the process has run on the thread pool, it may have as
            // many as it had apart from ASP.NET
            ThreadPool.SetMaxThreads(100 * Environment.ProcessorCount, mostPorts);
#endif
            await host.Client.GetStringAsync($"{pages.Url}&hold={held}");
            await WaitForAsync(() => pages.Count, held, "threads of the pool were held at once");

            // with so few threads left that the queue would hold back a request from this computer
            var text = await SoonAsync(host.Client.GetStringAsync("/Thread.ashx"));
            Assert.Equal((held * 2).ToString(CultureInfo.InvariantCulture), Lines.Get(text, "minThreads"));
            var left = int.Parse(Lines.Get(text, "maxThreads")!, CultureInfo.InvariantCulture) - int.Parse(Lines.Get(text, "busyThreads")!, CultureInfo.InvariantCulture);
            Assert.True(left < 76 * Environment.ProcessorCount, $"The pool had {left} threads left, too many for ASP.NET's queue to hold back any request.");

            var config = Path.Combine(host.SitePath, "web.config");
            File.WriteAllText(config, File.ReadAllText(config) + "\r\n<!-- changed -->");
            await WaitForAsync(() => host.Log.Entries.Any(entry => entry.Contains("it takes over from the last")) ? 1 : 0, 1, "new AppDomains took over", 60);
        }
        finally
        {
            await pages.GoAsync();
            await host.Client.GetStringAsync($"/Thread.ashx?min={before}");
#if !NET
            ThreadPool.SetMaxThreads(most, mostPorts);
#endif
        }
    }

    [Fact]
    public async Task ApplicationHasOnlySoManyThreadsAtOnce()
    {
        const int Most = 3;
        using var pages = new WaitingPages();
        await using var host = await SiteHost.StartAsync(configure: options => options.MaxConcurrentThreads = Most);
        var waiting = Enumerable.Range(0, Most * 2).Select(_ => host.Client.GetAsync(pages.Url)).ToArray();
        try
        {
            await WaitForAsync(() => pages.Count, Most, "pages ran at once");

            // one whose client gives up before its turn never runs
            using (var client = host.CreateClient())
            {
                client.Timeout = TimeSpan.FromSeconds(1);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync(pages.Url));
            }

            Assert.Equal(Most, pages.Count);
            Assert.Single(host.Log.Entries, entry => entry.Contains($"as it has all {Most} threads it may have at once"));
        }
        finally
        {
            await pages.GoAsync(waiting);
        }

        foreach (var request in waiting)
            Assert.Equal(HttpStatusCode.OK, (await request).StatusCode);

        Assert.Equal(waiting.Length, pages.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ApplicationHasOneThreadAtLeast(int count)
    {
        var options = new SystemWebApplicationOptions();
        Assert.Equal(Environment.ProcessorCount * 100, options.MaxConcurrentThreads);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxConcurrentThreads = count);
    }

#if !NET
    /// <summary>
    /// As ASP.NET counts them, where .NET Framework's <see cref="Environment.ProcessorCount"/> counts all of the computer's.
    /// </summary>
    [Fact]
    public void ThreadsAreCountedForTheProcessorsTheProcessMayRunOn()
    {
        using var process = Process.GetCurrentProcess();
        var affinity = process.ProcessorAffinity;
        process.ProcessorAffinity = (IntPtr)1;
        try
        {
            Assert.Equal(100, new SystemWebApplicationOptions().MaxConcurrentThreads);
        }
        finally
        {
            process.ProcessorAffinity = affinity;
        }
    }

    /// <summary>
    /// With <see cref="SystemWebThreads.ThreadPool"/>, on .NET Framework, pages run on the thread pool that ASP.NET keeps to
    /// 100 threads per processor at most as it creates an AppDomain. Pages that block could take them all, as many as
    /// <see cref="SystemWebApplicationOptions.MaxConcurrentThreads"/> lets in, and then nothing would run on the pool again,
    /// not even the tasks they wait for. So once an application runs on the pool, the library puts back the most the pool had
    /// apart from ASP.NET, whichever application ASP.NET comes up for after that. The test's own code runs on the pool too, so
    /// a thread of its own does the asking, and lets the pages go however that went.
    /// </summary>
    [Fact]
    public async Task PagesThatTakeAllThePoolsThreadsHoldUpNothingForGood()
    {
        const int Pages = 100;
        var before = SiteHost.CopySite();
        var other = SiteHost.CopySite();
        using var process = Process.GetCurrentProcess();
        var affinity = process.ProcessorAffinity;
        ThreadPool.GetMinThreads(out var minimum, out var ports);
        try
        {
            // one processor, for which ASP.NET has the pool keep 100 threads at most, and the application let in as many pages
            // at once, which the pool starts threads for without delay
            process.ProcessorAffinity = (IntPtr)1;
            ThreadPool.SetMinThreads(Pages, ports);
            using var pages = new WaitingPages();
            await using var host = await SiteHost.StartAsync((app, site) =>
            {
                app.Map("/core", core => core.Run(context => context.Response.WriteAsync("core")));

                // ASP.NET comes up for one before, and for one later
                app.MapSystemWeb("/before", before, options => options.Threads = SystemWebThreads.Dedicated);
                app.MapSystemWeb("/other", other, options =>
                {
                    options.Threads = SystemWebThreads.Dedicated;
                    options.StartImmediately = false;
                });
                app.MapSystemWeb("/", site, options => options.Threads = SystemWebThreads.ThreadPool);
            });

            // compiled first: else the pages wait for the first to compile it, which the rest of the pool's threads queue
            // behind, so that the pool has to add threads before any page runs
            await host.Client.GetStringAsync("/Thread.ashx");
            var seen = await Task.Factory.StartNew(() => TakeAllThePoolsThreads(host.Address, pages, Pages), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var coreAnswered = Says(seen.Core, "core");
            var otherAnswered = Says(seen.Other, "pong");
            Assert.True(seen.Ran == Pages && coreAnswered && otherAnswered && seen.Most > Pages && seen.Answered == Pages,
                $"{seen.Ran} of {Pages} pages ran at once; /core was {(coreAnswered ? "" : "not ")}answered ({First(seen.Core)}), and the other application {(otherAnswered ? "" : "not ")}({First(seen.Other)}); the pool had {seen.Most} threads at most; {seen.Answered} pages were answered with 200.");

            // and the log says each time it went down, for the application and for the other, which ASP.NET came up for later;
            // not for the one before, which it may have come up for before any application ran on the thread pool
            foreach (var path in new[] { "/", "/other" })
                Assert.Contains(host.Log.Records, record => record.EventId.Id == 450 && record.Level == LogLevel.Information && record.Message.StartsWith($"As ASP.NET came up for {path} at ", StringComparison.Ordinal) && record.Message.Contains(" maximum went down to 100 worker threads; "));
        }
        finally
        {
            process.ProcessorAffinity = affinity;

            // the minimum only: the most threads the pool may have, the library keeps as the pool had it apart from ASP.NET,
            // and what was read before may have been ASP.NET's
            ThreadPool.SetMinThreads(minimum, ports);
            SiteHost.Delete(before);
            SiteHost.Delete(other);
        }
    }

    /// <summary>
    /// Has <paramref name="count"/> pages wait, and then each for a task of its own; asks <c>/core</c> and the other
    /// application meanwhile, and reads the most threads the pool may have; then lets the pages go, giving the pool room first
    /// if it has none, and counts those answered with 200.
    /// </summary>
    static (int Ran, string Core, string Other, int Most, int Answered) TakeAllThePoolsThreads(Uri address, WaitingPages pages, int count)
    {
        var clients = new List<TcpClient>();
        try
        {
            for (var i = 0; i < count; i++)
                clients.Add(Send(address, pages.Url + "&task=1"));

            for (var stopwatch = Stopwatch.StartNew(); pages.Count < count && stopwatch.Elapsed < TimeSpan.FromSeconds(30);)
                Thread.Sleep(50);

            var ran = pages.Count;
            var core = Ask(address, "/core", TimeSpan.FromSeconds(20));
            var other = Ask(address, "/other/Ping.ashx", TimeSpan.FromSeconds(60));
            ThreadPool.GetMaxThreads(out var most, out _);
            Release(pages, count);
            var answered = clients.Count(client => Answer(client, TimeSpan.FromSeconds(60)).StartsWith("HTTP/1.1 200 ", StringComparison.Ordinal));
            return (ran, core, other, most, answered);
        }
        finally
        {
            Release(pages, count);
            foreach (var client in clients)
                client.Dispose();
        }
    }

    /// <summary>
    /// Whether an answer is a 200 with <paramref name="text"/> in it, in one chunk or not.
    /// </summary>
    static bool Says(string answer, string text) => answer.StartsWith("HTTP/1.1 200 ", StringComparison.Ordinal) && answer.Contains("\r\n" + text);

    /// <summary>
    /// The first line of an answer, or why there is none.
    /// </summary>
    static string First(string answer) => answer.Split('\r', '\n')[0];

    /// <summary>
    /// Lets the pages go on, once the pool may have more threads than they hold, or what they wait for would never run.
    /// </summary>
    static void Release(WaitingPages pages, int count)
    {
        ThreadPool.GetMaxThreads(out var most, out var ports);
        if (most <= count)
            ThreadPool.SetMaxThreads(count * 2, ports);

        _ = pages.GoAsync();
    }

    /// <summary>
    /// Sends a request for <paramref name="path"/> on a connection of its own, which it returns.
    /// </summary>
    static TcpClient Send(Uri address, string path)
    {
        var client = new TcpClient() { NoDelay = true };
        try
        {
            client.Connect(IPAddress.Loopback, address.Port);
            var request = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: {address.Authority}\r\nConnection: close\r\n\r\n");
            client.GetStream().Write(request, 0, request.Length);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// What a path is answered with, on a connection of its own, or why it isn't within <paramref name="timeout"/>.
    /// </summary>
    static string Ask(Uri address, string path, TimeSpan timeout)
    {
        using var client = Send(address, path);
        return Answer(client, timeout);
    }

    /// <summary>
    /// The answer on a connection, or why there is none, nothing having come for <paramref name="timeout"/>.
    /// </summary>
    static string Answer(TcpClient client, TimeSpan timeout)
    {
        try
        {
            client.ReceiveTimeout = (int)timeout.TotalMilliseconds;
            using var reader = new StreamReader(client.GetStream(), Encoding.ASCII, false, 1024, leaveOpen: true);
            return reader.ReadToEnd();
        }
        catch (IOException e)
        {
            return e.Message;
        }
    }
#endif

    /// <summary>
    /// A recycle is what helps an application whose pages all hang: the next AppDomain may have as many threads again.
    /// </summary>
    [Theory]
    [InlineData(SystemWebRecycling.OnChange)]
    [InlineData(SystemWebRecycling.Overlapped)]
    public async Task RequestsThatWaitForAThreadGoToTheNextAppDomain(SystemWebRecycling recycling)
    {
        const int Most = 2;
        using var pages = new WaitingPages();
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            options.Recycling = recycling;
            options.MaxConcurrentThreads = Most;
        });

        var old = Lines.Get(await host.Client.GetStringAsync("/Thread.ashx"), "appDomain");
        var waiting = Enumerable.Range(0, Most).Select(_ => host.Client.GetStringAsync(pages.Url)).ToArray();
        try
        {
            await WaitForAsync(() => pages.Count, Most, "pages ran at once");
            var next = Enumerable.Range(0, 5).Select(_ => host.Client.GetStringAsync("/Thread.ashx")).ToArray();
            await Task.Delay(500);
            Assert.All(next, request => Assert.False(request.IsCompleted));

            var config = Path.Combine(host.SitePath, "web.config");
            File.WriteAllText(config, File.ReadAllText(config) + "\r\n<!-- changed -->");
            foreach (var request in next)
            {
                Assert.Same(request, await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(60))));
                Assert.NotEqual(old, Lines.Get(await request, "appDomain"));
            }
        }
        finally
        {
            await pages.GoAsync(waiting);
        }

        foreach (var request in waiting)
            Assert.Equal(old, Lines.Get(await request, "appDomain"));
    }

    /// <summary>
    /// And on to the one after it, however often that is.
    /// </summary>
    [Fact]
    public async Task RequestWaitsForAThreadInAsManyAppDomainsAsItTakes()
    {
        const int Count = 6;
        using var pages = new WaitingPages();
        await using var host = await SiteHost.StartAsync(configure: options => options.MaxConcurrentThreads = 1);

        // each AppDomain runs one of them, which holds its only thread
        var waiting = Enumerable.Range(0, Count).Select(_ => host.Client.GetStringAsync(pages.Url)).ToArray();
        try
        {
            var config = Path.Combine(host.SitePath, "web.config");
            for (var i = 1; i < Count; i++)
            {
                await WaitForAsync(() => pages.Count, i, "pages ran at once");
                File.WriteAllText(config, File.ReadAllText(config) + "\r\n<!-- changed -->");
            }

            await WaitForAsync(() => pages.Count, Count, "pages ran at once");
        }
        finally
        {
            await pages.GoAsync(waiting);
        }

        Assert.Equal(Count, (await Task.WhenAll(waiting)).Select(text => Lines.Get(text, "appDomain")).Distinct().Count());
    }

    /// <summary>
    /// A host that stops still has them run. Once it has waited as long as it may, and has cut them off, none runs any more, nor
    /// holds up the AppDomain's end.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostStopsWhileRequestsWaitForAThread(bool inTime)
    {
        const int Most = 2;
        var arrived = 0;
        using var pages = new WaitingPages();
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use((context, next) =>
            {
                Interlocked.Increment(ref arrived);
                return next();
            });
            app.MapSystemWeb("/", site, options => options.MaxConcurrentThreads = Most);
        }, shutdownTimeout: TimeSpan.FromSeconds(inTime ? 60 : 1));

        var waiting = Enumerable.Range(0, Most * 5).Select(_ => host.Client.GetAsync(pages.Url)).ToArray();
        var stopping = Task.CompletedTask;
        try
        {
            await WaitForAsync(() => Math.Min(arrived, pages.Count + waiting.Length - Most), waiting.Length, "requests had come");
            stopping = host.StopAsync();
            if (inTime)
                await Task.Delay(500);
            else
                await WaitForAsync(() => waiting.Count(request => request.IsCompleted), waiting.Length, "requests were cut off");
        }
        finally
        {
            await pages.GoAsync(waiting);
        }

        await stopping;
        Assert.Contains(host.Log.Entries, entry => entry.Contains("ASP.NET for / at ") && entry.Contains(" stopped in "));
        Assert.Equal(inTime ? waiting.Length : Most, pages.Count);
        Assert.Equal(inTime ? waiting.Length : 0, waiting.Count(request => request.Status == TaskStatus.RanToCompletion && request.Result.StatusCode == HttpStatusCode.OK));
    }

    /// <summary>
    /// Nor do clients that send slowly hold up each other, be it a page that waits for them or what follows an <c>await</c>, which
    /// the thread pool runs.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("&later=1")]
    public async Task ManyClientsMaySendAtOnce(string query)
    {
        // many more than the pool starts with, and it adds but one or two a second by itself
        await using var host = await SiteHost.StartAsync();
        await host.Client.GetStringAsync("/Upload.ashx?outcome=x");
        var count = Environment.ProcessorCount * 4;
        using var minimum = query == "" ? PoolMinimum.ForPagesThatBlock(count) : null;
        using var begun = new Barrier(count);
        var answers = new string[count];
        var threads = Enumerable.Range(0, count).Select(i => new Thread(() => answers[i] = Upload(host.Address, query, begun)) { IsBackground = true }).ToArray();
        var stopwatch = Stopwatch.StartNew();
        foreach (var thread in threads)
            thread.Start();
        foreach (var thread in threads)
            Assert.True(thread.Join(TimeSpan.FromSeconds(60)), $"After 60 seconds not all of {count} uploads were answered.");

        Assert.All(answers, answer => Assert.StartsWith("HTTP/1.1 200 ", answer));
        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// Sends 200 KB, all but the first part once the others have sent theirs too, and returns how the answer starts, or why
    /// there is none. On a thread of its own, as on .NET Framework the tests have theirs from the server's pool.
    /// </summary>
    static string Upload(Uri address, string query, Barrier begun)
    {
        try
        {
            using var client = new TcpClient() { NoDelay = true, ReceiveTimeout = 60_000 };
            client.Connect(IPAddress.Loopback, address.Port);
            var stream = client.GetStream();
            var head = Encoding.ASCII.GetBytes($"POST /Upload.ashx?how=whole{query} HTTP/1.1\r\nHost: localhost\r\nContent-Length: 200000\r\n\r\n");
            var body = new byte[200_000];
            stream.Write(head, 0, head.Length);
            stream.Write(body, 0, 60_000);
            begun.SignalAndWait();
            stream.Write(body, 60_000, 140_000);
            var answer = new byte[100];
            return Encoding.ASCII.GetString(answer, 0, stream.Read(answer, 0, answer.Length));
        }
        catch (IOException e)
        {
            return e.Message;
        }
    }

    [Theory]

    // a page has none of the pool's, what follows an await has, and a request that waits asynchronously has none at all
    [InlineData("whole", 0)]
    [InlineData("whole&later=1", 1)]
    [InlineData("async&later=1", 0)]
    public async Task ThreadOfThePoolThatWaitsForABodyIsMadeUpFor(string how, int threads)
    {
#if !NET
        // with ThreadPool a page has one of the pool's too
        if (how == "whole" && Suite.Threads == SystemWebThreads.ThreadPool)
            threads = 1;
#endif

        await using var host = await SiteHost.StartAsync();
        await AreThreadsMadeUpForAsync(host, threads,
            connection => connection.SendAsync($"POST /Upload.ashx?how={how}&size=1000000 HTTP/1.1\r\nHost: localhost\r\nContent-Length: 200000\r\nConnection: close\r\n\r\n" + new string('x', 100_000)),
            async connection =>
            {
                await connection.SendAsync(new string('x', 100_000));
                Assert.StartsWith("HTTP/1.1 200 ", await connection.ReadAsync(null));
            });
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("&how=async", 0)]
    public async Task SoIsOneThatWaitsForAFileToGoOut(string query, int threads)
    {
        await using var host = await SiteHost.StartAsync();
        using (var file = File.Create(Path.Combine(host.SitePath, "App_Data", "large.bin")))
            file.SetLength(30_000_000);

        await AreThreadsMadeUpForAsync(host, threads,
            connection => connection.SendAsync($"GET /Later.ashx?file=large.bin{query} HTTP/1.1\r\nHost: localhost\r\n\r\n"),
            connection =>
            {
                connection.Leave(reset: true);
                return Task.CompletedTask;
            });
    }

    /// <summary>
    /// Checks that the pool has room for <paramref name="threads"/> more threads for each of a few requests, from when they
    /// have begun to when they have ended.
    /// </summary>
    static async Task AreThreadsMadeUpForAsync(SiteHost host, int threads, Func<RawConnection, Task> begin, Func<RawConnection, Task> end)
    {
        const int Count = 20;

        // some of these pages, an upload's that reads its whole body before any await under ThreadPool, wait for their
        // clients on threads of the server's pool, which on .NET 10 nothing makes up for
        using var minimum = PoolMinimum.ForPagesThatWaitForClients(Count);

        var before = await GetThreadsAtRestAsync(host);
        var connections = await Task.WhenAll(Enumerable.Range(0, Count).Select(_ => RawConnection.OpenAsync(host.Address)));
        try
        {
            foreach (var connection in connections)
                await begin(connection);

            // the pool starts that many more at once, and may have that many more, up to the most it can have
            await WaitForThreadsAsync(host, now => now.Min == before.Min + threads * Count && now.Max == Math.Min(before.Max + threads * Count, short.MaxValue) && now.Busy >= Count == (threads > 0));
        }
        finally
        {
            foreach (var connection in connections)
            {
                await end(connection);
                connection.Dispose();
            }
        }

        // until they are done
        await WaitForThreadsAsync(host, now => now.Min == before.Min && now.Max == before.Max);
    }

    static async Task<(int Min, int Max, int Busy)> GetThreadsAsync(SiteHost host)
    {
        var lines = await host.Client.GetStringAsync("/Thread.ashx");
        return (int.Parse(Lines.Get(lines, "minThreads")!), int.Parse(Lines.Get(lines, "maxThreads")!), int.Parse(Lines.Get(lines, "busyThreads")!));
    }

    /// <summary>
    /// The thread pool once no request of another test's waits in it any more.
    /// </summary>
    static async Task<(int Min, int Max, int Busy)> GetThreadsAtRestAsync(SiteHost host)
    {
        var rest = await GetThreadsAsync(host);
        for (var stopwatch = Stopwatch.StartNew(); stopwatch.Elapsed < TimeSpan.FromSeconds(1); await Task.Delay(50))
        {
            var now = await GetThreadsAsync(host);
            if (now.Min >= rest.Min)
                continue;

            rest = now;
            stopwatch.Restart();
        }

        return rest;
    }

    static async Task WaitForThreadsAsync(SiteHost host, Func<(int Min, int Max, int Busy), bool> done)
    {
        var now = await GetThreadsAsync(host);
        for (var stopwatch = Stopwatch.StartNew(); !done(now); now = await GetThreadsAsync(host))
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), $"After 30 seconds the thread pool still had {now}.");
            await Task.Delay(50);
        }

        // and stays so
        await Task.Delay(200);
        now = await GetThreadsAsync(host);
        Assert.True(done(now), $"The thread pool had {now}.");
    }

    /// <summary>
    /// As many as ASP.NET's own queue would let wait, not counting those whose clients have gone, which never run.
    /// </summary>
    [Fact]
    public async Task OnlySoManyRequestsWaitForAThread()
    {
        const int Limit = 3;
        var arrived = 0;
        using var pages = new WaitingPages();
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            var config = Path.Combine(site, "web.config");
            File.WriteAllText(config, File.ReadAllText(config).Replace("<httpRuntime ", $"<httpRuntime appRequestQueueLimit=\"{Limit}\" "));
            app.Use((context, next) =>
            {
                Interlocked.Increment(ref arrived);
                return next();
            });
            app.MapSystemWeb("/", site, options => options.MaxConcurrentThreads = 1);
        });

        var requests = new List<Task<HttpResponseMessage>>() { host.Client.GetAsync(pages.Url) };
        try
        {
            await WaitForAsync(() => pages.Count, 1, "pages ran");

            // as many as may wait, whose clients give up
            using (var client = host.CreateClient())
            {
                client.Timeout = TimeSpan.FromSeconds(1);
                await Task.WhenAll(Enumerable.Range(0, Limit)
                    .Select(_ => Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync(pages.Url))));
            }

            // once the server has seen them go, as many again may wait, and no more
            await Task.Delay(1000);
            requests.AddRange(Enumerable.Range(0, Limit).Select(_ => host.Client.GetAsync("/Ping.ashx")));
            await WaitForAsync(() => arrived, 1 + Limit * 2, "requests came");
            await Task.Delay(1000);
            using (var client = host.CreateClient())
            {
                // rather than wait for ever, should it
                client.Timeout = TimeSpan.FromSeconds(10);
                using var refused = await client.GetAsync("/Ping.ashx");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            }

            Assert.Single(host.Log.Entries, entry => entry.Contains($"as {Limit} wait for a thread already"));
        }
        finally
        {
            await pages.GoAsync(requests.ToArray());
        }

        foreach (var request in requests)
            Assert.Equal(HttpStatusCode.OK, (await request).StatusCode);

        Assert.Equal(1, pages.Count);
    }

    [DllImport("kernel32.dll")]
    static extern int GetCurrentThreadId();

    /// <summary>
    /// Skips a test of an abort or an interrupt that comes once the request has ended, for an application that runs on the
    /// thread pool: it strikes whatever the thread runs next, which is the server's own code, as under IIS. On .NET 10 it waits
    /// until the thread next calls into .NET Framework, for whatever reason, and <c>Thread.Abort</c> returns only then. That is
    /// the application's to answer for, not the library's.
    /// </summary>
    static void SkipLateAbortOfAPoolThread() => Assert.SkipWhen(Suite.Threads == SystemWebThreads.ThreadPool, "A late abort of a thread of the pool's strikes the server.");

    static async Task WaitForAsync(Func<int> count, int expected, string what, int seconds = 30)
    {
        for (var stopwatch = Stopwatch.StartNew(); ; await Task.Delay(50))
        {
            var now = count();
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(seconds), $"Only {now} of {expected} {what} in time.");
            if (now >= expected)
                return;
        }
    }

    /// <summary>
    /// What a path is answered with, for which it has 5 seconds. A thread of the test's own asks, once
    /// <paramref name="ready"/>, or after 3 seconds: on .NET Framework the test goes on on the same thread pool as the server,
    /// and would notice only late that it is held up.
    /// </summary>
    static Task<string> AskAsync(Uri address, string path, Func<bool> ready)
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try
            {
                SpinWait.SpinUntil(ready, TimeSpan.FromSeconds(3));
                using var client = new TcpClient(address.Host, address.Port) { ReceiveTimeout = 5000 };
                var request = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.0\r\nHost: {address.Authority}\r\n\r\n");
                client.GetStream().Write(request, 0, request.Length);
                using var reader = new StreamReader(client.GetStream());
                answer.SetResult(reader.ReadToEnd());
            }
            catch (Exception e)
            {
                answer.SetException(e);
            }
        }) { IsBackground = true }.Start();
        return answer.Task;
    }

    /// <summary>
    /// What a request that nothing holds up is answered with.
    /// </summary>
    static async Task<T> SoonAsync<T>(Task<T> request)
    {
        Assert.Same(request, await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(5))));
        return await request;
    }

}
