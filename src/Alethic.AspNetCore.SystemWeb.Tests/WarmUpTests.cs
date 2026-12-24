using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What a new AppDomain of an application that recycles overlapped is asked for before it takes over, and what answers will
/// do.
/// </summary>
public sealed class WarmUpTests : OverlappedTests
{

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    unsafe delegate int WarmUpEntry(byte* request, int length, long id);

    const string FailingPage = "<%@ Page Language=\"C#\" %><% throw new System.Exception(\"no page\"); %>";

    /// <summary>
    /// Asks for something only IIS's integrated mode has, as the response goes out: an error, which no client sees, unless the
    /// page has sent something itself by then.
    /// </summary>
    const string HidesTheServer = "void Application_PreSendRequestHeaders() { Response.Headers.Remove(\"Server\"); }";

    const string NotFound = "throw new HttpException(404, \"no such thing\");";

    /// <summary>
    /// A step of an asynchronous page that ends with a 404.
    /// </summary>
    const string NotFoundAtTheEnd = "AddOnPreRenderCompleteAsync((s, e, callback, state) => { var done = new System.Threading.Tasks.TaskCompletionSource<int>(state); System.Threading.Tasks.Task.Delay(50).ContinueWith(_ => { done.SetResult(0); callback(done.Task); }); return done.Task; }, _ => { " + NotFound + " });";

    [Fact]
    public async Task NewAppDomainWarmsUpWithTheUrlsInOrder()
    {
        await using var host = await StartAsync(options =>
        {
            options.WarmUpUrls.Add("/state/State.ashx?a=b%20c");
            options.WarmUpUrls.Add("https://www.example.com/start/Default.aspx");
            options.WarmUpUrls.Add("http://www.example.com:8080/nowhere.aspx");

            // a folder, which a client would be sent to
            options.WarmUpUrls.Add("/start?a=b");
        });

        Greet("hello from web.config", "edited");
        await WaitForStateAsync(host, state => Lines.Get(state, "greeting") == "edited");

        var id = Read("started").Last();
        Assert.Equal(new[]
        {
            $"{id} http://localhost/start/Default.aspx /start/ 127.0.0.1",
            $"{id} http://localhost/state/State.ashx?a=b c /state/State.ashx?a=b%20c 127.0.0.1",
            $"{id} https://www.example.com/start/Default.aspx /start/Default.aspx 127.0.0.1",
            $"{id} http://www.example.com:8080/nowhere.aspx /nowhere.aspx 127.0.0.1",
            $"{id} http://localhost/start/Default.aspx?a=b /start/?a=b 127.0.0.1",
        }, Read("warmed"));

        // past a page that isn't there, which the log says, as its URL may be mistyped
        Assert.Contains(Log.Entries, entry => entry.StartsWith("Warning Alethic.AspNetCore.SystemWeb.Applications: The new ASP.NET AppDomain for / at ", StringComparison.Ordinal) && entry.Contains(" answered http://www.example.com:8080/nowhere.aspx with 404 in ") && entry.EndsWith("Is the URL in WarmUpUrls mistyped?", StringComparison.Ordinal));
    }

    /// <summary>
    /// The host's request values are for its clients' requests: no function runs for those a new AppDomain warms up with,
    /// which carry none.
    /// </summary>
    [Fact]
    public async Task WarmUpsRunNoRequestFunctions()
    {
        var runs = 0;
        await using var host = await StartAsync(options => options.RequestValues["runs"] = _ => Interlocked.Increment(ref runs));
        Assert.Equal(1, Volatile.Read(ref runs));

        Greet("hello from web.config", "edited");
        await WaitForAsync(() => CountLogged(TookOver) == 1, "the new AppDomain taking over");

        Assert.NotEmpty(Read("warmed"));
        Assert.Equal(1, Volatile.Read(ref runs));
    }

    /// <summary>
    /// A new AppDomain has the application's values before it is warmed up, and its warm-ups carry no request values.
    /// </summary>
    [Fact]
    public async Task WarmUpsSeeApplicationValuesButNoRequestValues()
    {
        Write("start/Seen.ashx", SeenHandler);
        await using var host = await StartAsync(options =>
        {
            options.WarmUpUrls.Clear();
            options.WarmUpUrls.Add("/start/Seen.ashx");
            options.ApplicationValues["Shop.Name"] = "shop";
            options.RequestValues["Shop.User"] = _ => "u1";
        });

        Greet("hello from web.config", "edited");
        await WaitForAsync(() => CountLogged(TookOver) == 1, "the new AppDomain taking over");

        var seen = File.ReadAllLines(Data("seen"));
        Assert.NotEmpty(seen);
        Assert.All(seen, line => Assert.Equal("data: shop, item: none", line));
    }

    /// <summary>
    /// A handler to warm up with, which notes in <c>App_Data\seen</c> what it finds of the application's value
    /// <c>Shop.Name</c> and of the request value <c>Shop.User</c>.
    /// </summary>
    const string SeenHandler = """
        <%@ WebHandler Language="C#" Class="Seen" %>
        public class Seen : System.Web.IHttpHandler
        {
            public bool IsReusable { get { return false; } }

            public void ProcessRequest(System.Web.HttpContext context)
            {
                object data = System.AppDomain.CurrentDomain.GetData("Shop.Name");
                object item = context.Items["Shop.User"];
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.Web.HttpRuntime.AppDomainAppPath, "App_Data", "seen"), "data: " + (data ?? "none") + ", item: " + (item ?? "none") + "\n");
            }
        }
        """;

    [Fact]
    public async Task ApplicationBelowTheRootWarmsUpWithItsOwnRoot()
    {
        await using var host = await MapAsync("/legacy", options => options.WarmUpUrls.Add("/state/State.ashx"));
        Assert.Equal("hello from web.config", Lines.Get(await host.Client.GetStringAsync("/legacy/state/State.ashx"), "greeting"));

        Greet("hello from web.config", "edited");
        await WaitForAsync(() => CountLogged(TookOver) == 1, "the new AppDomain taking over");
        Assert.Equal("edited", Lines.Get(await host.Client.GetStringAsync("/legacy/state/State.ashx"), "greeting"));

        var id = Read("started").Last();
        Assert.Equal(new[]
        {
            $"{id} http://localhost/legacy/Default.aspx /legacy/ 127.0.0.1",
            $"{id} http://localhost/legacy/state/State.ashx /legacy/state/State.ashx 127.0.0.1",
        }, Read("warmed"));
    }

    [Fact]
    public async Task RegisteredApplicationWarmsUpWithTheHeadersItGetsWithEveryRequest()
    {
        // a page that fails without them, as it may
        Write("start/Default.aspx", "<%@ Page Language=\"C#\" %><% System.IO.File.AppendAllText(Server.MapPath(\"~/App_Data/forwarded\"), Request.Headers[\"X-Forwarded-Prefix\"].Trim() + \" \" + Request.Headers[\"X-Forwarded-Proto\"] + \" \" + Request.Headers[\"X-Forwarded-Host\"] + \" \" + Request.Headers[\"X-Forwarded-For\"] + \"\\n\"); %>");
        await using var host = await SiteHost.StartAsync((app, _) => app.MapSystemWebApplication("/tenants/blue", "shop"), log: Log, register: (services, _) => services.AddSystemWebApplication("shop", "/shop", Site, options =>
        {
            options.Recycling = SystemWebRecycling.Overlapped;
            options.WarmUpUrls.Clear();
            options.WarmUpUrls.Add("/start/");
        }));
        await host.Client.GetStringAsync("/tenants/blue/start/");

        Greet("hello from web.config", "edited");
        await WaitForAsync(() => CountLogged(TookOver) + CountLogged(Failed) > 0, "what comes of the new AppDomain");
        Assert.Equal(1, CountLogged(TookOver));

        // at its own root, as it is the host that asks
        Assert.Equal(new[] { $"/tenants/blue http {host.Address.Authority} 127.0.0.1", "/shop http localhost 127.0.0.1" }, Read("forwarded"));
    }

    [Fact]
    public async Task WithoutWarmUpUrlsTheNewOneTakesOverBeforeItStarts()
    {
        await using var host = await StartAsync(options => options.WarmUpUrls.Clear());

        Greet("hello from web.config", "edited");
        await WaitForAsync(() => CountLogged(TookOver) == 1, "the new AppDomain taking over");
        Assert.Equal(1, Started);
        Assert.Equal("edited", Lines.Get(await GetStateAsync(host), "greeting"));
        Assert.Empty(Read("warmed"));
    }

    [Theory]
    [InlineData("/legacy", "start.aspx")]
    [InlineData("/legacy", "~/start.aspx")]
    [InlineData("/legacy", "ftp://localhost/legacy/start.aspx")]
    [InlineData("/legacy", "http://localhost/other/start.aspx")]
    [InlineData("/legacy", "/../start.aspx")]
    [InlineData("/legacy", "/bin/start.aspx")]
    [InlineData("/legacy", "http://localhost:0/legacy/start.aspx")]
    [InlineData("/legacy", "")]
    public async Task UrlThatIsNotTheApplicationsIsRefused(string virtualPath, string url)
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => MapAsync(virtualPath, options => options.WarmUpUrls.Add(url)));
        Assert.Contains($"can't warm up with {url}:", error.Message);
    }

    [Fact]
    public async Task UrlWithAPasswordIsRefusedWithoutRepeatingIt()
    {
        // no request would have it, and the log would
        var error = await Assert.ThrowsAsync<ArgumentException>(() => MapAsync("/legacy", options => options.WarmUpUrls.Add("http://me:secret@localhost/legacy/start.aspx")));
        Assert.Contains("can't warm up with a URL that names a user", error.Message);
        Assert.DoesNotContain("secret", error.Message);
    }

    [Theory]

    // which ASP.NET answers with the 404 of what it doesn't find
    [InlineData("", "<%@ Page Language=\"C#\" MasterPageFile=\"~/Missing.master\" %>", "Missing.master")]
    [InlineData("", "<%@ Page Language=\"C#\" %><%@ Register TagPrefix=\"a\" TagName=\"b\" Src=\"~/Missing.ascx\" %>", "Missing.ascx")]
    [InlineData("", "<%@ Page Language=\"C#\" %><script runat=\"server\">void Page_PreInit() { MasterPageFile = \"~/Missing.master\"; }</script>", "Missing.master")]
    [InlineData("", "<%@ Page Language=\"C#\" %><script runat=\"server\">void Page_Load() { Controls.Add(LoadControl(\"~/Missing.ascx\")); }</script>", "Missing.ascx")]
    [InlineData("", "<%@ Page Language=\"C#\" %><script runat=\"server\">string text = System.IO.File.ReadAllText(\"C:\\\\missing\\\\text.txt\");</script>", "text.txt")]
    [InlineData("void Application_Start() { throw new Exception(\"it does not start\", new HttpException(404, \"not there\")); }", null, "it does not start")]

    // which it only notes, as the answer is on its way, where a client would see it
    [InlineData(HidesTheServer, "<%@ Page Language=\"C#\" %>before<% Response.Flush(); %>after", "PlatformNotSupportedException")]

    // which the application hides
    [InlineData("void Application_Error() { Server.ClearError(); Response.Redirect(\"~/sorry.html\"); }", FailingPage, "no page")]
    [InlineData("void Application_Error() { Server.ClearError(); Response.Write(\"sorry\"); Response.Flush(); Response.Close(); }", FailingPage, "no page")]
    public async Task ErrorThatDoesNotLookLikeOneKeepsTheNewOneFromServing(string code, string? page, string error)
    {
        Log.Expect(Failed).Expect("was to warm up with failed");
        await using var host = await StartAsync();
        var before = await GetStateAsync(host);

        Write("Global.asax", $"<%@ Application Language=\"C#\" %><script runat=\"server\">{code}</script>");
        if (page != null)
            Write("start/Default.aspx", page);

        await WaitForAsync(() => CountLogged(Failed) + CountLogged(TookOver) > 0, "what comes of the new AppDomain");
        Assert.Equal(0, CountLogged(TookOver));
        Assert.Equal(Lines.Get(before, "appDomain"), Lines.Get(await GetStateAsync(host), "appDomain"));
        Assert.Contains(LogCapture.EntriesFor(Log.AppId), e => e.Contains("was to warm up with failed") && e.Contains(error));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("<%@ Page Language=\"C#\" %><% " + NotFound + " %>")]
    [InlineData("<%@ Page Language=\"C#\" %><% throw new HttpException(404, \"no such thing\", new System.IO.FileNotFoundException()); %>")]
    [InlineData("<%@ Page Language=\"C#\" %><% Response.Write(\"that's all\"); Response.Flush(); Response.Close(); %>")]

    // which needs what every browser sends
    [InlineData("<%@ Page Language=\"C#\" %><script runat=\"server\">protected override void InitializeCulture() { System.Threading.Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.CreateSpecificCulture(Request.UserLanguages[0]); }</script>")]
    public async Task AnswerWithoutAnErrorOfTheApplicationsWillDo(string? page)
    {
        await using var host = await StartAsync();
        if (page != null)
            Write("start/Default.aspx", page);
        else
            File.Delete(Path.Combine(Site, "start/Default.aspx"));

        // even one the application hides, as any other
        Write("Global.asax", "<%@ Application Language=\"C#\" %><script runat=\"server\">void Application_Error() { Server.ClearError(); Response.Redirect(\"~/sorry.html\"); }</script>");
        await TheNewOneTakesOverAsync();
    }

    [Fact]
    public async Task ErrorThatNoClientSeesWillDo()
    {
        await using var host = await StartAsync();
        Write("Global.asax", $"<%@ Application Language=\"C#\" %><script runat=\"server\">{HidesTheServer}</script>");
        await TheNewOneTakesOverAsync();

        // though the host's log says so, of a client's request, as for any error ASP.NET answers with
        host.Log.Expect("failed on GET /start/, and answered 200");
        Assert.Equal("started", await host.Client.GetStringAsync("/start/"));
    }

    [Theory]

    // pages that ASP.NET runs on another thread, or in steps, as it did before 4.5; what they throw comes wrapped
    [InlineData("<httpRuntime />", "<%@ Page Language=\"C#\" AspCompat=\"true\" %><% " + NotFound + " %>")]
    [InlineData("<httpRuntime />", "<%@ Page Language=\"C#\" Async=\"true\" %><script runat=\"server\">void Page_Load() { " + NotFoundAtTheEnd + " }</script>")]
    [InlineData("<httpRuntime targetFramework=\"4.8\" />", "<%@ Page Language=\"C#\" Async=\"true\" %><script runat=\"server\">void Page_Load() { " + NotFoundAtTheEnd + " }</script>")]

    // an application turned off, which answers everything with a 404
    [InlineData("<httpRuntime enable=\"false\" />", null)]
    public async Task SoWillOneAfterAChangeOfSettings(string settings, string? page)
    {
        await using var host = await StartAsync();
        if (page != null)
            Write("start/Default.aspx", page);

        Replace("web.config", "<httpRuntime targetFramework=\"4.8\" />", settings);
        Write("bin/changed.txt", "");
        await TheNewOneTakesOverAsync();
    }

    [Fact]
    public async Task NoClientGetsAnAnswerMadeForTheWarmUp()
    {
        Write("start/Default.aspx", "<%@ Page Language=\"C#\" %><%@ OutputCache Duration=\"3600\" VaryByParam=\"None\" %><% System.IO.File.AppendAllText(Server.MapPath(\"~/App_Data/rendered\"), Request.Url.Port + \" \" + ClientScript.GetType().Name + \" \" + (Request.Browser.EcmaScriptVersion.Major > 0 && Request.Browser.W3CDomVersion.Major > 0) + \"\\n\"); %>port: <%= Request.Url.Port %>");
        await using var host = await StartAsync();
        Greet("hello from web.config", "edited");
        await TheNewOneTakesOverAsync();

        for (var i = 0; i < 2; i++)
            Assert.Equal(host.Address.Port.ToString(), Lines.Get(await host.Client.GetStringAsync("/start/"), "port"));

        // rendered for the warm-up, as for a browser that runs scripts, and once more for all the others
        Assert.Equal(new[] { "80 ClientScriptManager True", $"{host.Address.Port} ClientScriptManager False" }, Read("rendered"));
    }

    [Fact]
    public async Task RequestThatEndsWithoutAnAnswerIsAFailure()
    {
        var failure = await WarmUpAsync((_, id) =>
        {
            End(id, -1);
            return 1;
        });

        Assert.StartsWith("It answered http://localhost/ with 500.", failure);
    }

    /// <summary>
    /// What the suite has compared of the thread before and after each call: a call that leaves it changed is an error, which
    /// fails the test whose host it is. The thread's context comes back as the thread's work ends, and the context that the
    /// work was given, from a task of the pool's here, has no synchronization context.
    /// </summary>
    [Fact]
    public async Task CallThatLeavesItsThreadChangedIsAnError()
    {
        Assert.Null(await Task.Run(() => WarmUpAsync((_, id) =>
        {
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            End(id, 200);
            return 1;
        })));

        Assert.Equal(1, CountLogged("Error Alethic.AspNetCore.SystemWeb.Threads: The call into the ASP.NET application for / with the request to / left its thread changed: synchronization context: none -> System.Threading.SynchronizationContext."));
    }

#if !NET

    /// <summary>
    /// As when an application has aborted the thread, once its last request had ended. On .NET 10 the call throws the same way,
    /// but no test can have it do so.
    /// </summary>
    [Theory]
    [InlineData(2, null, SystemWebThreads.Dedicated)]
    [InlineData(3, "It answered http://localhost/ with 500.", SystemWebThreads.Dedicated)]
    [InlineData(2, null, SystemWebThreads.ThreadPool)]
    [InlineData(3, "It answered http://localhost/ with 500.", SystemWebThreads.ThreadPool)]
    public async Task RequestThatDidNotGetThereIsHandedOverAgainOnANewThread(int exceptions, string? expected, SystemWebThreads mode)
    {
        var threads = new List<int>();
        var failure = await WarmUpAsync((_, id) =>
        {
            threads.Add(Thread.CurrentThread.ManagedThreadId);
            if (threads.Count <= exceptions)
                throw new InvalidOperationException("the thread's");

            End(id, 200);
            return 1;
        }, mode);

        Assert.Equal(expected, failure?.Substring(0, expected?.Length ?? 0));
        Assert.Equal(3, threads.Count);
        Assert.Equal(3, threads.Distinct().Count());

        // each attempt that is followed by another is the log's at Debug, and the last that fails an error, with the path
        Assert.Equal(2, CountLogged("Debug Alethic.AspNetCore.SystemWeb.Requests: Calling into the ASP.NET application for / with the request to / failed before ASP.NET had taken the request; it is tried again."));
        Assert.Equal(expected == null ? 0 : 1, CountLogged("Error Alethic.AspNetCore.SystemWeb.Requests: The request to / could not be handed to the ASP.NET application for / at "));
    }

    /// <summary>
    /// When that comes as the call returns.
    /// </summary>
    [Theory]
    [InlineData(SystemWebThreads.Dedicated)]
    [InlineData(SystemWebThreads.ThreadPool)]
    public async Task RequestThatDidGetThereIsNotHandedOverAgain(SystemWebThreads mode)
    {
        var calls = 0;
        Assert.Null(await WarmUpAsync((request, id) =>
        {
            calls++;
            Marshal.WriteInt32(request, 1);
            End(id, 200);
            throw new InvalidOperationException("the thread's");
        }, mode));

        Assert.Equal(1, calls);
        Assert.Equal(1, CountLogged("Debug Alethic.AspNetCore.SystemWeb.Requests: Calling into the ASP.NET application for / with the request to / threw as it returned, after ASP.NET had taken the request, which goes on."));
    }

#endif

    /// <summary>
    /// What comes of warming up with one URL in what stands in for an AppDomain: a function that gets the request and its ID,
    /// on the threads <paramref name="mode"/> says. What is logged meanwhile goes to <see cref="OverlappedTests.Log"/>.
    /// </summary>
    async Task<string?> WarmUpAsync(Func<IntPtr, long, int> process, SystemWebThreads mode = SystemWebThreads.Dedicated)
    {
        var application = new OverlappedApplication("/", new SystemWebApplicationOptions { PhysicalPath = Site, Threads = mode }, Log.CreateLogs());
        var (slot, entry) = CreateSlot(process);
        var failure = await new WarmUp(application, ["/"]).RunAsync(slot);
        GC.KeepAlive(entry);
        return failure;
    }

    /// <summary>
    /// The slot, with what has to live as long as it is called.
    /// </summary>
    static unsafe (HostSlot Slot, Delegate Entry) CreateSlot(Func<IntPtr, long, int> process)
    {
        WarmUpEntry entry = (request, _, id) => process((IntPtr)request, id);
        var slot = new HostSlot(0);
        slot.Table->WarmUp = Marshal.GetFunctionPointerForDelegate(entry);
        return (slot, entry);
    }

    /// <summary>
    /// Ends a request with a status, or -1 for a response that can't be handed over.
    /// </summary>
    static unsafe void End(long id, int status)
    {
        var flush = new NativeFlush() { StatusCode = status, End = 1 };
        RequestState.FromId(id).OnFlush(&flush);
    }

    async Task TheNewOneTakesOverAsync()
    {
        await WaitForAsync(() => CountLogged(Failed) + CountLogged(TookOver) > 0, "what comes of the new AppDomain");
        Assert.Equal(0, CountLogged(Failed));
    }

}
