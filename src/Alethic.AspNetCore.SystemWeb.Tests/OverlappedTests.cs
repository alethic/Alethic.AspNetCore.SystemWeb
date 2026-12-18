using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What the tests of overlapped recycling share. Each has its own copy of the site, whose <c>Application_Start</c> writes a
/// line to <c>App_Data\started</c>, and then waits for as long as there is an <c>App_Data\wait</c>: with that, a test looks
/// at what happens while a new AppDomain starts for as long as it likes. A line in <c>App_Data\unloaded</c> follows when
/// that AppDomain unloads, and <c>App_Data\warmed</c> has one for each warm-up request. One that starts with an
/// <c>App_Data\race</c> tells ASP.NET of a change once the host has ended its wait for changes, and writes a line to
/// <c>App_Data\raced</c>.
/// </summary>
public abstract class OverlappedTests : IDisposable
{

    /// <summary>
    /// What the log says when a new AppDomain could not take over.
    /// </summary>
    protected const string Failed = "could not take over";

    /// <summary>
    /// What the log says when one has.
    /// </summary>
    protected const string TookOver = "it takes over from the last";

    /// <summary>
    /// For code of the site: whether ASP.NET has decided to unload the AppDomain it runs in, which it says after the reason.
    /// </summary>
    protected const string IsGoing = "(bool)typeof(System.Web.Hosting.HostingEnvironment).GetProperty(\"ShutdownInitiated\", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null)";

    const string GlobalAsax = """
        <%@ Application Language="C#" %>
        <%@ Import Namespace="System.IO" %>
        <script runat="server">
            static string Data(string file) { return Path.Combine(HttpRuntime.AppDomainAppPath, "App_Data", file); }

            // another AppDomain may be writing to the file
            static void Note(string file, string line)
            {
                while (true)
                {
                    try { File.AppendAllText(Data(file), AppDomain.CurrentDomain.Id + line + "\n"); return; }
                    catch (DirectoryNotFoundException) { return; } // the test has ended
                    catch (IOException) { System.Threading.Thread.Sleep(10); }
                }
            }

            void Application_Start()
            {
                Note("started", "");
                AppDomain.CurrentDomain.DomainUnload += delegate { Note("unloaded", ""); };
                if (File.Exists(Data("race")))
                    new System.Threading.Thread(Race) { IsBackground = true }.Start();
                while (File.Exists(Data("wait")))
                    System.Threading.Thread.Sleep(20);
            }

            // once ASP.NET has decided to unload the AppDomain, and the host has ended its wait for other changes, tells it
            // of one more, as a change it was being told of at that moment would
            static void Race()
            {
                var nonPublic = System.Reflection.BindingFlags.NonPublic;
                var going = typeof(System.Web.Hosting.HostingEnvironment).GetProperty("ShutdownInitiated", nonPublic | System.Reflection.BindingFlags.Static);
                var runtime = typeof(HttpRuntime).GetField("_theRuntime", nonPublic | System.Reflection.BindingFlags.Static).GetValue(null);
                var last = typeof(HttpRuntime).GetProperty("LastShutdownAttemptTime", nonPublic | System.Reflection.BindingFlags.Instance);
                while (!(bool)going.GetValue(null) || (DateTime)last.GetValue(runtime) != DateTime.MinValue)
                    System.Threading.Thread.Sleep(1);

                HttpRuntime.UnloadAppDomain();
                Note("raced", "");
            }

            void Application_BeginRequest()
            {
                if (Request.UserAgent == "Mozilla/5.0 (compatible; Alethic.AspNetCore.SystemWeb-WarmUp)")
                    Note("warmed", " " + Request.Url + " " + Request.RawUrl + " " + Request.UserHostAddress);
            }
        </script>
        """;

    /// <summary>
    /// A handler that says which AppDomain runs it, and what that has read of <c>web.config</c>. Alone in its folder, as
    /// ASP.NET compiles a folder's pages and handlers together, and the site's own has many.
    /// </summary>
    const string State = "<%@ WebHandler Language=\"C#\" Class=\"State\" %> public class State : System.Web.IHttpHandler { public bool IsReusable { get { return false; } } public void ProcessRequest(System.Web.HttpContext c) { c.Response.Write(\"appDomain: \" + System.AppDomain.CurrentDomain.Id + \" \" + System.Web.HttpRuntime.AppDomainId + \"\\nappId: \" + System.Web.HttpRuntime.AppDomainAppId + \"\\ngreeting: \" + System.Configuration.ConfigurationManager.AppSettings[\"Greeting\"] + \"\\nshutdownReason: \" + System.Web.Hosting.HostingEnvironment.ShutdownReason + \"\\n\"); } }";

    protected OverlappedTests()
    {
        Write("Global.asax", GlobalAsax);
        Write("state/State.ashx", State);

        // what a new AppDomain warms up with, alone in its folder too
        Write("start/Default.aspx", "<%@ Page Language=\"C#\" %>started");
    }

    public void Dispose() => SiteHost.Delete(Site);

    protected string Site { get; } = SiteHost.CopySite();

    protected LogCapture Log { get; } = new LogCapture();

    /// <summary>
    /// Serves the site.
    /// </summary>
    protected Task<SiteHost> MapAsync(string virtualPath = "/", Action<SystemWebApplicationOptions>? configure = null) => SiteHost.StartAsync((app, _) => app.MapSystemWeb(virtualPath, Site, options =>
    {
        options.Recycling = SystemWebRecycling.Overlapped;
        configure?.Invoke(options);
    }), log: Log);

    /// <summary>
    /// Serves the site, which warms up with a page of its own, and has answered a request, so that its first
    /// <c>Application_Start</c> has run.
    /// </summary>
    protected async Task<SiteHost> StartAsync(Action<SystemWebApplicationOptions>? configure = null)
    {
        var host = await MapAsync(configure: options =>
        {
            options.WarmUpUrls.Clear();
            options.WarmUpUrls.Add("/start/");
            configure?.Invoke(options);
        });

        Assert.Equal("hello from web.config", Lines.Get(await host.Client.GetStringAsync("/state/State.ashx"), "greeting"));
        return host;
    }

    protected string Data(string file) => Path.Combine(Site, "App_Data", file);

    /// <summary>
    /// How many AppDomains have run <c>Application_Start</c>, or begun to.
    /// </summary>
    protected int Started => Read("started").Length;

    /// <summary>
    /// How many of those have unloaded.
    /// </summary>
    protected int Unloaded => Read("unloaded").Length;

    /// <summary>
    /// The lines of a file the site may be writing to, which this lets it.
    /// </summary>
    protected string[] Read(string data)
    {
        var lines = new List<string>();
        try
        {
            using var reader = new StreamReader(new FileStream(Data(data), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            while (reader.ReadLine() is { } line)
                lines.Add(line);
        }
        catch (IOException)
        {
            // not there yet
        }

        return lines.ToArray();
    }

    protected void Write(string file, string content)
    {
        var path = Path.Combine(Site, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    protected void Replace(string file, string before, string after)
    {
        var text = File.ReadAllText(Path.Combine(Site, file));
        Assert.Contains(before, text);
        Write(file, text.Replace(before, after));
    }

    /// <summary>
    /// Changes what <c>web.config</c> has the site say, which has ASP.NET recycle it.
    /// </summary>
    protected void Greet(string before, string after) => Replace("web.config", before, after);

    /// <summary>
    /// Has another AppDomain start, for a change to <c>bin</c>, and stay at it until <c>App_Data\wait</c> is deleted.
    /// </summary>
    protected async Task RecycleAndHoldAsync()
    {
        var started = Started;
        Write("App_Data/wait", "");
        Write($"bin/{Guid.NewGuid():N}.txt", "");
        await WaitForAsync(() => Started == started + 1, "another AppDomain starting");
    }

    protected static Task<string> GetStateAsync(SiteHost host) => host.Client.GetStringAsync("/state/State.ashx");

    protected int CountLogged(string text) => Log.Entries.Count(e => e.Contains(text));

    /// <summary>
    /// As <see cref="CountLogged"/>, for what the .NET Framework side says of the application's AppDomains.
    /// </summary>
    protected int CountLoggedOfAppDomains(string text) => LogCapture.EntriesFor(Log.AppId).Count(e => e.Contains(text));

    /// <summary>
    /// Waits for something other than a request's answer, while <paramref name="meanwhile"/> is done over and over.
    /// </summary>
    protected static Task WaitForAsync(Func<bool> done, string what, Func<Task>? meanwhile = null, int seconds = 60) => WaitForAsync(done, () => what, meanwhile, seconds);

    /// <summary>
    /// As the other <c>WaitForAsync</c>, saying what it waited for as <paramref name="what"/> has it once it has waited too
    /// long: with what came instead, say.
    /// </summary>
    protected static async Task WaitForAsync(Func<bool> done, Func<string> what, Func<Task>? meanwhile = null, int seconds = 60)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!done())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(seconds))
                Assert.Fail($"Not within {seconds} seconds: {what()}.");

            if (meanwhile != null)
                await meanwhile();

            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Waits until the state is as <paramref name="done"/> wants it, failing the test if any request fails.
    /// </summary>
    protected static async Task<string> WaitForStateAsync(SiteHost host, Func<string, bool> done)
    {
        var state = await GetStateAsync(host);
        await WaitForAsync(() => done(state), "a request answered as expected", async () => state = await GetStateAsync(host));
        return state;
    }

    protected static async Task WaitForStatusAsync(SiteHost host, HttpStatusCode status, string body, int seconds = 60)
    {
        var expected = (int)status + " " + body;
        var last = "";
        await WaitForAsync(() => last == expected, () => $"an answer of {expected}; the last was {last.TrimEnd()}", async () =>
        {
            var response = await host.Client.GetAsync("/state/State.ashx");
            var text = await response.Content.ReadAsStringAsync();
            last = (int)response.StatusCode + " " + (text.Contains(body) ? body : text);
        }, seconds);
    }

}
