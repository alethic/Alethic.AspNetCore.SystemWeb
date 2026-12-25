using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// An application that recycles once another AppDomain has taken over: when that is, and when none does.
/// </summary>
public sealed class OverlappedRecycleTests : OverlappedTests
{

    /// <summary>
    /// A handler that has ASP.NET unload the application, for the reason it is given.
    /// </summary>
    const string Unload = """
        <%@ WebHandler Language="C#" Class="Unload" %>
        public class Unload : System.Web.IHttpHandler
        {
            public bool IsReusable { get { return false; } }

            public void ProcessRequest(System.Web.HttpContext c)
            {
                if (c.Request.QueryString["reason"] != "idle")
                {
                    System.Web.HttpRuntime.UnloadAppDomain();
                }
                else
                {
                    // as ASP.NET's idle timer does, which takes a minute at least
                    typeof(System.Web.HttpRuntime).GetMethod("SetShutdownReason", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).Invoke(null, new object[] { System.Web.ApplicationShutdownReason.IdleTimeout, "idle" });
                    System.Web.Hosting.HostingEnvironment.InitiateShutdown();
                }

                c.Response.Write("unloading");
            }
        }
        """;

    /// <summary>
    /// A handler that registers an object with ASP.NET, which writes <c>App_Data\stopped</c> when it is told to stop, and
    /// answers only once there is an <c>App_Data\finish</c>.
    /// </summary>
    const string Long = """
        <%@ WebHandler Language="C#" Class="Long" %>
        using System;
        using System.IO;
        using System.Web;
        using System.Web.Hosting;

        public class Long : IHttpHandler, IRegisteredObject
        {
            static string Data(string file) { return Path.Combine(HttpRuntime.AppDomainAppPath, "App_Data", file); }

            public bool IsReusable { get { return false; } }

            public void ProcessRequest(HttpContext c)
            {
                HostingEnvironment.RegisterObject(this);
                File.WriteAllText(Data("running"), "");
                while (!File.Exists(Data("finish")))
                    System.Threading.Thread.Sleep(20);

                c.Response.Write("appDomain: " + AppDomain.CurrentDomain.Id + " " + HttpRuntime.AppDomainId);
            }

            public void Stop(bool immediate)
            {
                File.WriteAllText(Data("stopped"), "");
                HostingEnvironment.UnregisterObject(this);
            }
        }
        """;

    [Fact]
    public async Task OldAppDomainServesUntilTheNewOneIsWarm()
    {
        Write("long/Long.ashx", Long);
        await using var host = await StartAsync();
        var before = await GetStateAsync(host);

        // under way from before the change until after the new AppDomain has taken over
        var running = host.Client.GetStringAsync("/long/Long.ashx");
        await WaitForAsync(() => File.Exists(Data("running")), "the long request running");

        Write("App_Data/wait", "");
        Greet("hello from web.config", "edited");
        await WaitForAsync(() => Started == 2, "another AppDomain starting");

        // no request waits for it, as it waits for this test
        for (var i = 0; i < 10; i++)
            foreach (var state in await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => GetStateAsync(host))))
            {
                Assert.Equal(Lines.Get(before, "appDomain"), Lines.Get(state, "appDomain"));
                Assert.Equal("hello from web.config", Lines.Get(state, "greeting"));
            }

        Assert.False(File.Exists(Data("stopped")));

        File.Delete(Data("wait"));
        var after = await WaitForStateAsync(host, state => Lines.Get(state, "greeting") == "edited");
        Assert.NotEqual(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
        Assert.Equal(Lines.Get(before, "appId"), Lines.Get(after, "appId"));
        Assert.Equal("None", Lines.Get(after, "shutdownReason"));
        Assert.Equal(2, Started);

        // only now is the old one told to go, which it does once its last request has finished
        await WaitForAsync(() => File.Exists(Data("stopped")), "the old AppDomain's object told to stop");
        Assert.False(running.IsCompleted);
        File.WriteAllText(Data("finish"), "");
        Assert.Equal(Lines.Get(before, "appDomain"), Lines.Get(await running, "appDomain"));
        await WaitForAsync(() => Unloaded == 1, "the old AppDomain unloaded");

        // and the one that took over gives way to the next in the same way
        Write("App_Data/wait", "");
        Greet("edited", "edited again");
        await WaitForAsync(() => Started == 3, "a third AppDomain starting");
        Assert.Equal(Lines.Get(after, "appDomain"), Lines.Get(await GetStateAsync(host), "appDomain"));
        File.Delete(Data("wait"));
        await WaitForStateAsync(host, state => Lines.Get(state, "greeting") == "edited again");
    }

    [Theory]
    [InlineData("web.config", "<configuration><not closed", "ConfigurationErrorsException")]
    [InlineData("App_Code/Broken.cs", "not C#", "Broken.cs")]
    [InlineData("Global.asax", "<%@ Application Language=\"C#\" %><script runat=\"server\">void Application_Start() { throw new System.Exception(\"it does not start\"); }</script>", "it does not start")]
    [InlineData("start/Default.aspx", "<%@ Page Language=\"C#\" %><% throw new System.Exception(\"no page\"); %>", "no page")]
    public async Task NewAppDomainThatDoesNotWorkNeverServes(string file, string content, string error)
    {
        Log.Expect(Failed).Expect("ASP.NET could not initialize the application in AppDomain ").Expect("was to warm up with failed");
        // a page that hides errors, as sites in use have, must not make one look as if it worked
        Replace("web.config", "<customErrors mode=\"Off\" />", "<customErrors mode=\"On\" defaultRedirect=\"~/sorry.html\" />");
        await using var host = await StartAsync(options =>
        {
            // of which the first and the last work, where one page doesn't
            options.WarmUpUrls.Insert(0, "/state/State.ashx");
            options.WarmUpUrls.Add("/state/State.ashx");

            // which can't load in one whose web.config doesn't parse, and the log is to say what is wrong all the same
            var order = ValueKinds.FromBin(Site).Value;
            options.RequestValues["order"] = _ => order;
            options.ApplicationValues["order"] = order;
        });
        var before = await GetStateAsync(host);
        var path = Path.Combine(Site, file);
        var good = File.Exists(path) ? File.ReadAllText(path) : null;
        async Task TheOldOneServes() => Assert.Equal(Lines.Get(before, "appDomain"), Lines.Get(await GetStateAsync(host), "appDomain"));

        // a page alone recycles nothing
        Write(file, content);
        Write("bin/changed.txt", "");
        await WaitForAsync(() => CountLogged(Failed) == 1, "the log saying that the new AppDomain could not take over", TheOldOneServes);
        Assert.Equal(1, CountLoggedOfAppDomains(error));

        // which goes, and the old one stays
        await WaitForAsync(() => CountLoggedOfAppDomains(" unloading (host ") == 1, "the new AppDomain unloading", TheOldOneServes);
        // for as long as the next attempt is sure to wait
        for (var stopwatch = Stopwatch.StartNew(); stopwatch.Elapsed < TimeSpan.FromSeconds(3);)
        {
            await TheOldOneServes();
            await Task.Delay(100);
        }

        Assert.Equal(1, CountLogged(Failed));
        Assert.Equal(1, CountLoggedOfAppDomains(" unloading (host "));

        // and once it works, it takes over
        if (good != null)
            Write(file, good);
        else
            File.Delete(path);

        var after = await WaitForStateAsync(host, state => Lines.Get(state, "appDomain") != Lines.Get(before, "appDomain"));
        Assert.Equal("None", Lines.Get(after, "shutdownReason"));
        Assert.Equal("hello from web.config", Lines.Get(after, "greeting"));
    }

    [Fact]
    public async Task ChangeWhileTheNewOneWarmsUpHasAnotherStart()
    {
        await using var host = await StartAsync();

        Write("App_Data/wait", "");
        Greet("hello from web.config", "half deployed");
        await WaitForAsync(() => Started == 2, "another AppDomain starting");

        // it goes, though it hasn't answered its warm-up request yet, and the next starts beside it
        Greet("half deployed", "deployed");
        await WaitForAsync(() => Started == 3, "a third AppDomain starting");
        Assert.Equal("hello from web.config", Lines.Get(await GetStateAsync(host), "greeting"));

        File.Delete(Data("wait"));
        var greetings = new HashSet<string?>();
        await WaitForStateAsync(host, state => greetings.Add(Lines.Get(state, "greeting")) && greetings.Contains("deployed"));
        Assert.DoesNotContain("half deployed", greetings);
        Assert.Equal(0, CountLogged(Failed));
    }

    [Fact]
    public async Task SoDoesOneThatAspNetWaitsToHaveMoreOf()
    {
        // ASP.NET has decided to unload the new AppDomain long before it stops it, or asks anyone
        SiteHost.WaitOutChanges(Site, 6);
        Replace("Global.asax", "while (File.Exists(Data(\"wait\")))", $"while (File.Exists(Data(\"wait\"))) if ({IsGoing} && !File.Exists(Data(\"noticed\"))) Note(\"noticed\", \"\"); else");
        await using var host = await StartAsync();

        Write("App_Data/wait", "");
        Greet("hello from web.config", "half deployed");
        await WaitForAsync(() => Started == 2, "another AppDomain starting");
        Greet("half deployed", "deployed");
        await WaitForAsync(() => Read("noticed").Length == 1, "that AppDomain hearing of the change");

        // and by now it is warm
        File.Delete(Data("wait"));
        var greetings = new HashSet<string?>();
        await WaitForStateAsync(host, state => greetings.Add(Lines.Get(state, "greeting")) && greetings.Contains("deployed"));
        Assert.DoesNotContain("half deployed", greetings);
        Assert.Equal(0, CountLogged(Failed));
    }

    [Fact]
    public async Task LogThatFailsDoesNotKeepTheNewOneFromServing()
    {
        await using var host = await StartAsync();
        Log.FailsOn = "answered http";
        Greet("hello from web.config", "edited");
        await WaitForStateAsync(host, state => Lines.Get(state, "greeting") == "edited");
        Assert.Equal(1, CountLogged(Log.FailsOn));
        Assert.Equal(0, CountLogged(Failed));
    }

    [Fact]
    public async Task AppDomainsThatUndoThemselvesAreAFailureToo()
    {
        Log.Expect(Failed);
        await using var host = await StartAsync();
        var before = await GetStateAsync(host);

        // a file of its own each time, which ASP.NET sees
        Write("Global.asax", "<%@ Application Language=\"C#\" %><script runat=\"server\">void Application_Start() { System.IO.File.WriteAllText(Server.MapPath(\"~/bin/\" + AppDomain.CurrentDomain.Id + \".txt\"), \"\"); for (var i = 0; i < 500 && !" + IsGoing + "; i++) System.Threading.Thread.Sleep(20); }</script>");
        await WaitForAsync(() => CountLogged(Failed) == 1, "the log saying that no new AppDomain could take over", async () =>
            Assert.Equal(Lines.Get(before, "appDomain"), Lines.Get(await GetStateAsync(host), "appDomain")));
        Assert.Equal(1 + 3, CountLoggedOfAppDomains(" up for / "));
    }

    [Fact]
    public async Task ApplicationThatChangesItselfAsItEndsRecyclesEverLessOften()
    {
        // which is once the next AppDomain has taken over, and watches the files. Each of them waits its turn behind those of
        // the tests beside this one
        Replace("Global.asax", "    void Application_BeginRequest()", "    void Application_End() { File.WriteAllText(Path.Combine(HttpRuntime.AppDomainAppPath, \"bin\", Guid.NewGuid().ToString() + \".txt\"), \"\"); }\n\n    void Application_BeginRequest()");
        await using var host = await StartAsync();

        Write("bin/changed.txt", "");
        await WaitForAsync(() => CountLogged("recycles over and over") == 1, "the log saying so", () => GetStateAsync(host), seconds: 180);
        Assert.Equal(1 + 3, Started);
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.Equal(1 + 3, Started);
        await WaitForAsync(() => CountLogged("recycles over and over") == 2, "the log saying so again", () => GetStateAsync(host), seconds: 180);
        Assert.Equal(1 + 4, Started);
        Assert.Equal(1, CountLogged("so the next starts in 10 s"));
        Assert.Equal(0, CountLogged(Failed));
    }

    [Fact]
    public async Task ApplicationStartThatAsksToUnloadRunsAgainForTheNextRequest()
    {
        // what it can't do without isn't there yet
        Replace("Global.asax", "        Note(\"started\", \"\");", "        Note(\"started\", \"\"); if (File.Exists(Data(\"down\"))) { HttpRuntime.UnloadAppDomain(); throw new Exception(\"down\"); }");
        Write("App_Data/down", "");
        Log.Expect("failed on GET /state/State.ashx");
        await using var host = await MapAsync();

        for (var i = 1; i <= 2; i++)
        {
            Assert.Equal(HttpStatusCode.InternalServerError, (await host.Client.GetAsync("/state/State.ashx")).StatusCode);
            await WaitForAsync(() => CountLoggedOfAppDomains(" unloading (host ") == i, "the AppDomain unloading");
        }

        File.Delete(Data("down"));
        await GetStateAsync(host);
        Assert.Equal(3, Started);
        Assert.Equal(0, CountLoggedOfAppDomains("serves until another has taken over"));
    }

    [Fact]
    public async Task UnloadAppDomainHasAnotherTakeOver()
    {
        Write("unload/Unload.ashx", Unload);
        await using var host = await StartAsync();
        var before = await GetStateAsync(host);

        Assert.Equal("unloading", await host.Client.GetStringAsync("/unload/Unload.ashx"));
        await WaitForStateAsync(host, state => Lines.Get(state, "appDomain") != Lines.Get(before, "appDomain"));
        Assert.Equal(2, Started);
        Assert.Equal(1, CountLoggedOfAppDomains("serves until another has taken over"));
    }

    [Fact]
    public async Task UnloadingItAgainChangesNothing()
    {
        Write("unload/Unload.ashx", Unload);
        await using var host = await StartAsync();
        var before = await GetStateAsync(host);
        await RecycleAndHoldAsync();

        // it is to unload already
        Assert.Equal("unloading", await host.Client.GetStringAsync("/unload/Unload.ashx"));
        Assert.Equal("unloading", await host.Client.GetStringAsync("/unload/Unload.ashx?reason=idle"));
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(Lines.Get(before, "appDomain"), Lines.Get(await GetStateAsync(host), "appDomain"));

        File.Delete(Data("wait"));
        await WaitForStateAsync(host, state => Lines.Get(state, "appDomain") != Lines.Get(before, "appDomain"));
    }

    [Fact]
    public async Task IdleAppDomainJustUnloads()
    {
        Write("unload/Unload.ashx", Unload);
        await using var host = await StartAsync();

        Assert.Equal("unloading", await host.Client.GetStringAsync("/unload/Unload.ashx?reason=idle"));
        await WaitForAsync(() => Unloaded == 1, "the AppDomain unloaded");

        // and no other starts before a request
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(1, Started);
        await GetStateAsync(host);
        Assert.Equal(2, Started);
    }

    [Fact]
    public async Task AppDomainThatCouldNotBeInitializedJustUnloads()
    {
        Log.Expect("ASP.NET could not initialize the application in AppDomain ");
        Write("App_Code/Broken.cs", "not C#");
        await using var host = await MapAsync(configure: options => options.StartImmediately = false);
        Assert.Equal(HttpStatusCode.InternalServerError, (await host.Client.GetAsync("/state/State.ashx")).StatusCode);

        // ASP.NET does so some seconds after the first request
        await WaitForAsync(() => CountLoggedOfAppDomains(" unloading (host ") == 1, "the AppDomain unloading");
        Assert.Equal(0, CountLoggedOfAppDomains("serves until another has taken over"));

        File.Delete(Path.Combine(Site, "App_Code/Broken.cs"));
        await WaitForStatusAsync(host, HttpStatusCode.OK, "greeting: hello from web.config");
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]

    // with the new one still waiting for more changes, longer than anyone waits for it to leave ASP.NET's table
    [InlineData(true, 15)]
    public async Task AppOfflineTakesTheApplicationOfflineAtOnce(bool whileAnotherStarts, int waitsForChanges)
    {
        if (waitsForChanges > 0)
            SiteHost.WaitOutChanges(Site, waitsForChanges);

        await using var host = await StartAsync();
        if (whileAnotherStarts)
        {
            Write("App_Data/wait", "");
            Greet("hello from web.config", "edited");
            await WaitForAsync(() => Started == 2, "another AppDomain starting");
        }

        Write("App_Offline.htm", "gone fishing");
        await WaitForStatusAsync(host, HttpStatusCode.ServiceUnavailable, "gone fishing", seconds: 10);
        Assert.Equal(1, CountLogged("is to be offline"));
        Assert.Equal(0, CountLogged("was still registered under app ID"));

        File.Delete(Data("wait"));
        File.Delete(Path.Combine(Site, "App_Offline.htm"));
        await WaitForStatusAsync(host, HttpStatusCode.OK, whileAnotherStarts ? "greeting: edited" : "greeting: hello from web.config");
        Assert.Equal(0, CountLogged(Failed));
    }

    [Fact]
    public async Task AChangeAsTheHostStopsAnAppDomainIsNotWaitedOut()
    {
        SiteHost.WaitOutChanges(Site, 15);
        await using var host = await StartAsync();

        // the new AppDomain's own thread stands in for a change ASP.NET is told of as the host stops it: the App_Offline.htm
        // the host stops it for, say
        Write("App_Data/race", "");
        Write("App_Data/wait", "");
        Greet("hello from web.config", "edited");
        await WaitForAsync(() => Started == 2, "another AppDomain starting");
        File.Delete(Data("race"));

        Write("App_Offline.htm", "gone fishing");
        await WaitForStatusAsync(host, HttpStatusCode.ServiceUnavailable, "gone fishing", seconds: 10);
        Assert.Single(Read("raced"));
        Assert.Equal(0, CountLogged("was still registered under app ID"));

        File.Delete(Data("wait"));
        File.Delete(Path.Combine(Site, "App_Offline.htm"));
        await WaitForStatusAsync(host, HttpStatusCode.OK, "greeting: edited");
    }

    [Fact]
    public async Task AppOfflineDoesNotWaitForTheNextAttempt()
    {
        Log.Expect(Failed).Expect("was to warm up with failed");
        await using var host = await StartAsync();
        Write("start/Default.aspx", "<%@ Page Language=\"C#\" %><% throw new System.Exception(\"no page\"); %>");
        Write("bin/changed.txt", "");
        await WaitForAsync(() => CountLogged(Failed) == 1, "the log saying that the new AppDomain could not take over");

        Write("App_Offline.htm", "gone fishing");
        await WaitForAsync(() => CountLogged("is to be offline") == 1, "the application going offline", seconds: 3);
        await WaitForStatusAsync(host, HttpStatusCode.ServiceUnavailable, "gone fishing");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingEndsARecycleUnderWay(bool failed)
    {
        await using var host = await StartAsync();
        if (failed)
        {
            // it waits before the next attempt
            Log.Expect(Failed).Expect("ASP.NET could not initialize the application in AppDomain ");
            Write("App_Code/Broken.cs", "not C#");
            await WaitForAsync(() => CountLogged(Failed) == 1, "the log saying that the new AppDomain could not take over");
        }
        else
        {
            Write("App_Data/wait", "");
            Greet("hello from web.config", "edited");
            await WaitForAsync(() => Started == 2, "another AppDomain starting");
        }

        var stopping = host.StopAsync();
        File.Delete(Data("wait"));
        await stopping;

        // every AppDomain has gone, or this would not be in the log, and no other comes, which would be 5 seconds after the
        // failure
        Assert.Equal(1, Log.Entries.Count(entry => entry.Contains("ASP.NET for / at ") && entry.Contains(" stopped in ")));
        await WaitForAsync(() => Unloaded == Started, "every AppDomain unloaded");
        var up = CountLoggedOfAppDomains(" up for / ");
        await Task.Delay(TimeSpan.FromSeconds(failed ? 12 : 2));
        Assert.Equal(up, CountLoggedOfAppDomains(" up for / "));
    }

    [Fact]
    public async Task ApplicationThatOptimizesCompilationsRecyclesOnChange()
    {
        // a new AppDomain would get the App_Code the old one has loaded
        Replace("web.config", "<compilation debug=\"true\"", "<compilation optimizeCompilations=\"true\" debug=\"true\"");
        Write("App_Code/Product.cs", "public static class Product { public static string Number() { return \"1\"; } }");
        Write("version/Default.aspx", "<%@ Page Language=\"C#\" %>version: <%= Product.Number() %>");
        await using var host = await StartAsync();
        Assert.Equal("1", Lines.Get(await host.Client.GetStringAsync("/version/"), "version"));
        Assert.Equal(1, CountLoggedOfAppDomains(" up for / "));

        Write("App_Code/Product.cs", "public static class Product { public static string Number() { return \"2\"; } }");
        await WaitForAsync(() => Unloaded == 1, "the AppDomain unloaded");
        Assert.Equal(1, Started);
        Assert.Equal("2", Lines.Get(await host.Client.GetStringAsync("/version/"), "version"));
        Assert.Equal(2, CountLoggedOfAppDomains("recycles as with OnChange, not Overlapped"));
    }

}
