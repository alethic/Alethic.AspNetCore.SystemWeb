using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// An application that never recycles, at <c>/never</c>. The same host serves another copy of the site at <c>/</c>, which
/// recycles on change, and a test makes each change to both, to the first one first: once the other has recycled, ASP.NET
/// has had the time to notice the change, and act on it, in the first too.
/// </summary>
public sealed class NeverRecycleTests : IDisposable
{

    /// <summary>
    /// A handler that says which AppDomain runs it, and what that has read of <c>web.config</c>. Alone in its folder, as
    /// ASP.NET compiles a folder's pages and handlers together, and the site's own has many.
    /// </summary>
    const string State = "<%@ WebHandler Language=\"C#\" Class=\"State\" %> public class State : System.Web.IHttpHandler { public bool IsReusable { get { return false; } } public void ProcessRequest(System.Web.HttpContext c) { c.Response.Write(\"appDomain: \" + System.AppDomain.CurrentDomain.Id + \" \" + System.Web.HttpRuntime.AppDomainId + \"\\nappId: \" + System.Web.HttpRuntime.AppDomainAppId + \"\\ngreeting: \" + System.Configuration.ConfigurationManager.AppSettings[\"Greeting\"] + \"\\nshutdownReason: \" + System.Web.Hosting.HostingEnvironment.ShutdownReason + \"\\n\"); } }";

    /// <summary>
    /// A handler that has ASP.NET unload the application.
    /// </summary>
    const string Unload = "<%@ WebHandler Language=\"C#\" Class=\"Unload\" %> public class Unload : System.Web.IHttpHandler { public bool IsReusable { get { return false; } } public void ProcessRequest(System.Web.HttpContext c) { System.Web.HttpRuntime.UnloadAppDomain(); c.Response.Write(\"unloading\"); } }";

    /// <summary>
    /// A handler that sends <c>download.txt</c>, and says in a header how many times it has run. <c>/expires</c> after its
    /// name has it say how long the response is good, and name the file it depends on in another way.
    /// </summary>
    const string Download = """
        <%@ WebHandler Language="C#" Class="Download" %>
        using System;
        using System.Web;
        using System.Web.Caching;

        public class Download : IHttpHandler
        {
            static int runs;

            public bool IsReusable { get { return false; } }

            public void ProcessRequest(HttpContext c)
            {
                string file = c.Server.MapPath("~/download.txt");
                c.Response.AppendHeader("X-Runs", System.Threading.Interlocked.Increment(ref runs).ToString());
                c.Response.Cache.SetCacheability(HttpCacheability.Public);
                if (c.Request.PathInfo == "/expires")
                {
                    c.Response.Cache.SetExpires(DateTime.Now.AddHours(1));
                    c.Response.AddCacheDependency(new CacheDependency(file));
                }
                else
                {
                    c.Response.AddFileDependency(file);
                }

                c.Response.TransmitFile(file);
            }
        }
        """;

    /// <summary>
    /// A WCF service, which answers a GET with a page about itself.
    /// </summary>
    const string Service = "<%@ ServiceHost Language=\"C#\" Service=\"Adder\" %> [System.ServiceModel.ServiceContract] public class Adder { [System.ServiceModel.OperationContract] public int Add(int a, int b) { return a + b; } }";

    /// <summary>
    /// App_Code with an output cache of the site's own, which keeps what it is given for good.
    /// </summary>
    const string OutputCache = """
        using System;
        using System.Collections.Concurrent;
        using System.Web.Caching;

        public class SiteOutputCache : OutputCacheProvider
        {
            static readonly ConcurrentDictionary<string, object> entries = new ConcurrentDictionary<string, object>();

            public override object Get(string key)
            {
                object entry;
                return entries.TryGetValue(key, out entry) ? entry : null;
            }

            public override object Add(string key, object entry, DateTime utcExpiry) { return entries.GetOrAdd(key, entry); }

            public override void Set(string key, object entry, DateTime utcExpiry) { entries[key] = entry; }

            public override void Remove(string key)
            {
                object entry;
                entries.TryRemove(key, out entry);
            }
        }
        """;

    /// <summary>
    /// App_Code whose <c>AppInitialize</c>, in the site's first AppDomain only, adds a file to <c>bin</c>, as a deployment
    /// under way would, and returns once ASP.NET has decided to unload the AppDomain for it. <c>App_Data\created</c> says
    /// which AppDomain that was.
    /// </summary>
    const string DeployingAppInitialize = """
        using System;
        using System.IO;
        using System.Reflection;
        using System.Threading;
        using System.Web;
        using System.Web.Hosting;

        public static class Deployment
        {
            public static void AppInitialize()
            {
                string created = Path.Combine(HttpRuntime.AppDomainAppPath, "App_Data", "created");
                if (File.Exists(created))
                    return;

                File.WriteAllText(created, "appDomain: " + AppDomain.CurrentDomain.Id + " " + HttpRuntime.AppDomainId);
                File.WriteAllText(Path.Combine(HttpRuntime.AppDomainAppPath, "bin", "deployed.txt"), "");

                // set before ASP.NET waits for other changes to follow, if it is told to
                PropertyInfo decided = typeof(HostingEnvironment).GetProperty("ShutdownInitiated", BindingFlags.NonPublic | BindingFlags.Static);
                for (int i = 0; i < 1000 && !(bool)decided.GetValue(null); i++)
                    Thread.Sleep(10);
            }
        }
        """;

    readonly string site = SiteHost.CopySite();

    public void Dispose() => SiteHost.Delete(site);

    Task<SiteHost> StartAsync(Action<SystemWebApplicationOptions>? configure = null) => SiteHost.StartAsync((app, recycling) =>
    {
        Write(site, "state/State.ashx", State);
        Write(recycling, "state/State.ashx", State);
        app.MapSystemWeb("/never", site, options =>
        {
            options.Recycling = SystemWebRecycling.Never;
            configure?.Invoke(options);
        });
        app.MapSystemWeb("/", recycling);
    });

    static void Write(string site, string file, string content)
    {
        var path = Path.Combine(site, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    static void Replace(string site, string file, string before, string after)
    {
        var text = File.ReadAllText(Path.Combine(site, file));
        Assert.Contains(before, text);
        Write(site, file, text.Replace(before, after));
    }

    [Theory]
    [InlineData("web.config", "")]
    [InlineData("web.config", "Single")]
    [InlineData("Global.asax", "")]
    [InlineData("bin/new.txt", "")]
    [InlineData("App_Code/New.cs", "")]
    public async Task ChangeThatRecyclesAnApplicationIsIgnored(string file, string fcnMode)
    {
        // what the site itself says of watching its files has no say either
        if (fcnMode != "")
            Replace(site, "web.config", "<httpRuntime ", $"<httpRuntime fcnMode=\"{fcnMode}\" ");

        await using var host = await StartAsync();
        var before = await host.Client.GetStringAsync("/never/state/State.ashx");
        var recycling = await host.Client.GetStringAsync("/state/State.ashx");

        foreach (var folder in new[] { site, host.SitePath })
        {
            if (file == "web.config")
                Replace(folder, file, "hello from web.config", "edited");
            else
                Write(folder, file, file == "Global.asax" ? "<%@ Application Language=\"C#\" %>" : "");
        }

        await WaitForAsync(host, "/state/State.ashx", text => Lines.Get(text, "appDomain") != Lines.Get(recycling, "appDomain"));

        var after = await host.Client.GetStringAsync("/never/state/State.ashx");
        Assert.Equal(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
        Assert.Equal("None", Lines.Get(after, "shutdownReason"));
        Assert.Equal("hello from web.config", Lines.Get(after, "greeting"));
    }

    [Fact]
    public async Task ApplicationIsNotTakenOffline()
    {
        await using var host = await StartAsync();
        var before = await host.Client.GetStringAsync("/never/state/State.ashx");
        await host.Client.GetStringAsync("/state/State.ashx");

        Write(site, "App_Offline.htm", "offline");
        Write(host.SitePath, "App_Offline.htm", "offline");
        await WaitForStatusAsync(host, "/state/State.ashx", HttpStatusCode.ServiceUnavailable);

        var after = await host.Client.GetStringAsync("/never/state/State.ashx");
        Assert.Equal(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
    }

    [Fact]
    public async Task PageStaysAsItWasCompiled()
    {
        // each alone in its folder, as ASP.NET compiles a folder's pages together, at the first request for one
        const string Page = "<%@ Page Language=\"C#\" %>marker: ORIGINAL";
        Write(site, "now/Page.aspx", Page);
        Write(site, "later/Page.aspx", Page);
        await using var host = await StartAsync();
        Write(host.SitePath, "now/Page.aspx", Page);
        Assert.Equal("ORIGINAL", Lines.Get(await host.Client.GetStringAsync("/never/now/Page.aspx"), "marker"));
        Assert.Equal("ORIGINAL", Lines.Get(await host.Client.GetStringAsync("/now/Page.aspx"), "marker"));

        Replace(site, "now/Page.aspx", "ORIGINAL", "EDITED");
        Replace(site, "later/Page.aspx", "ORIGINAL", "EDITED");
        Replace(host.SitePath, "now/Page.aspx", "ORIGINAL", "EDITED");
        await WaitForAsync(host, "/now/Page.aspx", text => Lines.Get(text, "marker") == "EDITED");

        Assert.Equal("ORIGINAL", Lines.Get(await host.Client.GetStringAsync("/never/now/Page.aspx"), "marker"));

        // one it had not compiled yet, it compiles as it is by now
        Assert.Equal("EDITED", Lines.Get(await host.Client.GetStringAsync("/never/later/Page.aspx"), "marker"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaticFilesAreServedAsTheyAre(bool refuseModules)
    {
        // a site may refuse modules it doesn't name itself, and serves its files right all the same. Without the machine's
        // assemblies, as Visual Studio has one among them that registers a module, and fails every such site
        if (refuseModules)
        {
            Replace(site, "web.config", "<httpRuntime ", "<httpRuntime allowDynamicModuleRegistration=\"false\" ");
            Replace(site, "web.config", "<compilation debug=\"true\" targetFramework=\"4.8\" />", "<compilation debug=\"true\" targetFramework=\"4.8\"><assemblies><clear /></assemblies></compilation>");
        }

        await using var host = await StartAsync();

        await StaticFileChanges.AreServedAsync(host.Client, "/never/", site);
    }

    [Fact]
    public async Task StaticFilesAreServedAsTheyAreAfterARequestOfTheStartUpCodes()
    {
        StaticFileChanges.RequestAtStart(site);
        await using var host = await StartAsync();
        StaticFileChanges.AssertRequestedAtStart(site);

        await StaticFileChanges.AreServedAsync(host.Client, "/never/", site);
    }

    [Fact]
    public async Task StaticFilesAreServedAsTheyAreWithACopyOfTheLibraryInBin()
    {
        // which earlier versions of the library wrote there, and which is where ASP.NET looks for an assembly by its name
        const string Shim = "Alethic.AspNetCore.SystemWeb.Shim.dll";
        Directory.CreateDirectory(Path.Combine(site, "bin"));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "systemweb", Shim), Path.Combine(site, "bin", Shim));
        await using var host = await StartAsync();

        await StaticFileChanges.AreServedAsync(host.Client, "/never/", site);
    }

    [Fact]
    public async Task HandlerThatSendsAFileRunsAsOftenAsWithFilesWatched()
    {
        Write(site, "files/Download.ashx", Download);
        Write(site, "download.txt", "first");
        await using var host = await StartAsync();

        // it doesn't say how long its response is good, so the output cache never takes it
        Assert.Equal(("first", "1"), await DownloadAsync(host, ""));
        Assert.Equal(("first", "2"), await DownloadAsync(host, ""));

        // here it does, and the cache answers, but not a client that wants none of it
        Assert.Equal(("first", "3"), await DownloadAsync(host, "/expires"));
        Assert.Equal(("first", "3"), await DownloadAsync(host, "/expires"));
        Assert.Equal(("first", "3"), await DownloadAsync(host, "/expires", "Cache-Control", "max-age=3600"));
        Assert.Equal(("first", "4"), await DownloadAsync(host, "/expires", "Cache-Control", "max-age=0"));
        Assert.Equal(("first", "5"), await DownloadAsync(host, "/expires", "Cache-Control", "no-cache"));
        Assert.Equal(("first", "6"), await DownloadAsync(host, "/expires", "Pragma", "no-cache"));
        Assert.Equal(("first", "6"), await DownloadAsync(host, "/expires"));

        // nor once the file it sends has changed
        Write(site, "download.txt", "longer than the first");
        Assert.Equal(("longer than the first", "7"), await DownloadAsync(host, "/expires"));
        Write(site, "download.txt", "short");
        Assert.Equal(("short", "8"), await DownloadAsync(host, "/expires"));
        Assert.Equal(("short", "8"), await DownloadAsync(host, "/expires"));
    }

    static async Task<(string Content, string Runs)> DownloadAsync(SiteHost host, string pathInfo, string? header = null, string? value = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/never/files/Download.ashx" + pathInfo);
        if (header != null)
            request.Headers.TryAddWithoutValidation(header, value);

        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadAsStringAsync(), response.Headers.GetValues("X-Runs").Single());
    }

    [Fact]
    public async Task StaticFilesAreServedAsTheyAreWithAnOutputCacheOfTheSites()
    {
        // which can't keep a check along with a response, and refuses one that has it
        Write(site, "App_Code/SiteOutputCache.cs", OutputCache);
        Replace(site, "web.config", "<system.web>", "<system.web><caching><outputCache defaultProvider=\"Site\"><providers><add name=\"Site\" type=\"SiteOutputCache\" /></providers></outputCache></caching>");
        await using var host = await StartAsync();

        foreach (var content in new[] { "the first version", "the second version, which is longer than the first", "the third" })
        {
            Write(site, "changing.txt", content);
            Assert.Equal(content, await host.Client.GetStringAsync("/never/changing.txt"));
            Assert.Equal(content, await host.Client.GetStringAsync("/never/changing.txt"));
        }
    }

    [Theory]
    [InlineData("One.aspx", "<%@ Page Language=\"C#\" %>one", "one", 1)]
    [InlineData("One.svc", Service, "<HTML>", 15)]
    public async Task PagesCompiledAgainDoNotEndTheApplication(string file, string content, string answer, int limit)
    {
        // which they do, with files watched: the first that ASP.NET compiles again, as it may be told, while its old assembly
        // is in use, which another file of the folder keeps it; or any, if that file is a service
        const string Debug = "<compilation debug=\"true\" targetFramework=\"4.8\" />";
        var release = $"<compilation debug=\"false\" numRecompilesBeforeAppRestart=\"{limit}\" targetFramework=\"4.8\" />";
        var recycling = SiteHost.CopySite();
        try
        {
            foreach (var folder in new[] { site, recycling })
            {
                Replace(folder, "web.config", Debug, release);
                Write(folder, "state/State.ashx", State);
                Write(folder, "pages/" + file, content);
                Write(folder, "pages/Two.aspx", "<%@ Page Language=\"C#\" %>two");
            }

            // an earlier run compiles the two together
            await using (var host = await StartBothAsync())
                foreach (var root in new[] { "/never", "" })
                    Assert.Contains(answer, await GetLocallyAsync(host, root + "/pages/" + file));

            foreach (var folder in new[] { site, recycling })
                Replace(folder, "pages/Two.aspx", "two", "two, edited");

            await using (var host = await StartBothAsync())
            {
                var before = await host.Client.GetStringAsync("/never/state/State.ashx");
                var other = await host.Client.GetStringAsync("/state/State.ashx");
                foreach (var root in new[] { "/never", "" })
                {
                    Assert.Contains(answer, await GetLocallyAsync(host, root + "/pages/" + file));
                    Assert.Equal("two, edited", await host.Client.GetStringAsync(root + "/pages/Two.aspx"));
                }

                await WaitForAsync(host, "/state/State.ashx", text => Lines.Get(text, "appDomain") != Lines.Get(other, "appDomain"));
                var after = await host.Client.GetStringAsync("/never/state/State.ashx");
                Assert.Equal(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
                Assert.Equal("None", Lines.Get(after, "shutdownReason"));
                Assert.Contains(answer, await GetLocallyAsync(host, "/never/pages/" + file));
            }
        }
        finally
        {
            SiteHost.Delete(recycling);
        }

        Task<SiteHost> StartBothAsync() => SiteHost.StartAsync((app, _) =>
        {
            app.MapSystemWeb("/never", site, options => options.Recycling = SystemWebRecycling.Never);
            app.MapSystemWeb("/", recycling);
        });
    }

    /// <summary>
    /// Requests a page by the only host name that WCF answers to outside IIS.
    /// </summary>
    static async Task<string> GetLocallyAsync(SiteHost host, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = "localhost";
        using var response = await host.Client.SendAsync(request);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, content);
        return content;
    }

    [Fact]
    public async Task ApplicationThatUnloadsItselfStartsAgainOnItsFilesAsTheyAreByThen()
    {
        Write(site, "unload/Unload.ashx", Unload);
        await using var host = await StartAsync();
        var before = await host.Client.GetStringAsync("/never/state/State.ashx");

        Replace(site, "web.config", "hello from web.config", "edited");
        Assert.Equal("hello from web.config", Lines.Get(await host.Client.GetStringAsync("/never/state/State.ashx"), "greeting"));
        Assert.Equal("unloading", await host.Client.GetStringAsync("/never/unload/Unload.ashx"));

        var next = await WaitForAsync(host, "/never/state/State.ashx", text => Lines.Get(text, "greeting") == "edited");
        Assert.NotEqual(Lines.Get(before, "appDomain"), Lines.Get(next, "appDomain"));
        Assert.Equal(Lines.Get(before, "appId"), Lines.Get(next, "appId"));

        // which ignores changes from then on, as the first did
        var recycling = await host.Client.GetStringAsync("/state/State.ashx");
        Replace(site, "web.config", "edited", "edited again");
        Replace(host.SitePath, "web.config", "hello from web.config", "edited");
        await WaitForAsync(host, "/state/State.ashx", text => Lines.Get(text, "appDomain") != Lines.Get(recycling, "appDomain"));
        Assert.Equal(Lines.Get(next, "appDomain"), Lines.Get(await host.Client.GetStringAsync("/never/state/State.ashx"), "appDomain"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Disabled")]
    public async Task ApplicationMayStopWatchingItsFoldersItself(string fcnMode)
    {
        if (fcnMode != "")
            Replace(site, "web.config", "<httpRuntime ", $"<httpRuntime fcnMode=\"{fcnMode}\" ");

        FolderDeletions.Ignore(site);
        await using var host = await StartAsync();

        Assert.Equal(FolderDeletions.Started, await host.Client.GetStringAsync("/never/" + FolderDeletions.Page));
    }

    [Theory]
    [InlineData("web.config", "<configuration><not closed", "web.config")]
    [InlineData("App_Code/Broken.cs", "not C#", "Broken.cs")]
    public async Task ApplicationThatCannotStartDoesOnceItIsFixed(string file, string content, string error)
    {
        var config = File.ReadAllText(Path.Combine(site, "web.config"));
        Write(site, file, content);
        await using var host = await StartAsync(options => options.StartImmediately = false);
        host.Log.Expect("ASP.NET could not initialize the application in AppDomain ");

        // ASP.NET's own error, not the host's, which has no body
        var failed = await host.Client.GetAsync("/never/state/State.ashx");
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Contains(error, await failed.Content.ReadAsStringAsync());

        File.Delete(Path.Combine(site, file));
        Write(site, "web.config", config);

        // ASP.NET doesn't notice, but it keeps no AppDomain it couldn't initialize for long
        await WaitForStatusAsync(host, "/never/state/State.ashx", HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task ChangeWhileItStartsHasItStartOver(int waitChangeNotification)
    {
        // which ASP.NET may be told to wait out first
        if (waitChangeNotification > 0)
            SiteHost.WaitOutChanges(site, waitChangeNotification);

        Write(site, "App_Code/Deployment.cs", DeployingAppInitialize);
        await using var host = await StartAsync();

        // what read the files before the change serves no longer than ASP.NET waits
        var first = Lines.Get(File.ReadAllText(Path.Combine(site, "App_Data", "created")), "appDomain")!;
        var next = await WaitForAsync(host, "/never/state/State.ashx", text => Lines.Get(text, "appDomain") != first);
        Assert.Equal("None", Lines.Get(next, "shutdownReason"));

        // the log says of each whether it ignores changes, and the first had seen one
        Assert.Contains("ignores changes", Assert.Single(Up(Lines.Get(next, "appDomain")!)));
        Assert.All(Up(first), entry => Assert.DoesNotContain("ignores changes", entry));

        // nor did the start wait along with ASP.NET: that one came up, to serve until it goes
        if (waitChangeNotification > 0)
            Assert.NotEmpty(Up(first));

        string[] Up(string appDomain) => LogCapture.EntriesFor(host.Log.AppId).Where(entry => entry.Contains(" up for ") && entry.Contains(appDomain.Split(' ')[1] + " ")).ToArray();
    }

    [Fact]
    public async Task UnknownRecyclingIsRefused()
    {
        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => StartAsync(options => options.Recycling = (SystemWebRecycling)99));

        Assert.Contains("recycle", error.Message);
    }

    /// <summary>
    /// Requests a page until <paramref name="done"/> says it changed, failing the test if any request fails.
    /// </summary>
    static async Task<string> WaitForAsync(SiteHost host, string path, Func<string, bool> done)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var response = await host.Client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var text = await response.Content.ReadAsStringAsync();
            if (done(text))
                return text;

            if (stopwatch.Elapsed > TimeSpan.FromSeconds(30))
                Assert.Fail($"{path} did not change within 30 seconds.");

            await Task.Delay(50);
        }
    }

    /// <summary>
    /// Requests a page until it is answered with <paramref name="status"/>, whatever comes before.
    /// </summary>
    static async Task WaitForStatusAsync(SiteHost host, string path, HttpStatusCode status)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var response = await host.Client.GetAsync(path);
            if (response.StatusCode == status)
                return;

            if (stopwatch.Elapsed > TimeSpan.FromSeconds(60))
                Assert.Fail($"{path} was not answered with {(int)status} within 60 seconds; it last was with {(int)response.StatusCode}.");

            await Task.Delay(50);
        }
    }

}
