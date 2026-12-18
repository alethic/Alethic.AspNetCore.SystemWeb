using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

using Microsoft.AspNetCore.Builder;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// An AppDomain that is to unload while a call into it takes longer than ASP.NET waits for its registered objects, the
/// library's among them, and for its requests.
/// </summary>
public sealed class ForcedUnloadTests : IDisposable
{

    /// <summary>
    /// A handler that writes <c>App_Data\begun</c>, waits for <c>App_Data\go</c>, and says which AppDomain it ran in;
    /// <c>App_Data\unloaded</c> follows when that unloads.
    /// </summary>
    const string Patient = """
        <%@ WebHandler Language="C#" Class="Patient" %>
        using System;
        using System.IO;
        using System.Threading;
        using System.Web;

        public class Patient : IHttpHandler
        {
            public bool IsReusable { get { return false; } }

            public void ProcessRequest(HttpContext context)
            {
                string data = context.Server.MapPath("~/App_Data");
                AppDomain.CurrentDomain.DomainUnload += delegate { File.WriteAllText(Path.Combine(data, "unloaded"), ""); };
                File.WriteAllText(Path.Combine(data, "begun"), "");
                while (!File.Exists(Path.Combine(data, "go")))
                    Thread.Sleep(20);

                context.Response.Write("appDomain: " + AppDomain.CurrentDomain.Id + " " + HttpRuntime.AppDomainId);
            }
        }
        """;

    readonly string site = SiteHost.CopySite();

    public ForcedUnloadTests()
    {
        var file = Path.Combine(site, "web.config");
        var config = File.ReadAllText(file);
        Assert.Contains("<httpRuntime ", config);
        File.WriteAllText(file, config.Replace("<httpRuntime ", "<hostingEnvironment shutdownTimeout=\"1\" /><httpRuntime shutdownTimeout=\"1\" "));
    }

    public void Dispose() => SiteHost.Delete(site);

    string Data(string file) => Path.Combine(site, "App_Data", file);

    [Fact]
    public async Task RequestEndsInTheAppDomainItBeganIn()
    {
        File.WriteAllText(Path.Combine(site, "Patient.ashx"), Patient);
        await using var host = await SiteHost.StartAsync((app, _) => app.MapSystemWeb("/", site));
        var before = Lines.Get(await host.Client.GetStringAsync("/Echo.aspx"), "appDomain");
        using var client = host.CreateClient();
        var running = client.GetStringAsync("/Patient.ashx");
        await WaitUntilAsync(() => File.Exists(Data("begun")), "The request did not begin");

        // the next AppDomain answers everyone else
        var config = Path.Combine(site, "web.config");
        File.WriteAllText(config, File.ReadAllText(config).Replace("hello from web.config", "edited"));
        var after = before;
        await WaitUntilAsync(() => (after = Lines.Get(host.Client.GetStringAsync("/Echo.aspx").GetAwaiter().GetResult(), "appDomain")) != before, "The application did not recycle");

        // ASP.NET stops the library a second time, out of patience, and then has as little with the request
        await WaitUntilAsync(() => LogCapture.EntriesFor(host.Log.AppId).Any(entry => entry.Contains("shutdownTimeout has run out") && entry.Contains("ASP.NET AppDomain " + before!.Split(' ')[1] + " (host ")), "ASP.NET did not run out of patience");
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.False(File.Exists(Data("unloaded")), "The AppDomain unloaded with a request in it.");
        Assert.False(running.IsCompleted);

        File.WriteAllText(Data("go"), "");
        Assert.Equal(before, Lines.Get(await running, "appDomain"));
        await WaitUntilAsync(() => File.Exists(Data("unloaded")), "The AppDomain did not unload");
        Assert.Equal(after, Lines.Get(await host.Client.GetStringAsync("/Echo.aspx"), "appDomain"));
    }

    [Fact]
    public async Task AppDomainStaysUntilTheLastCallHasReturned()
    {
        await using var host = await SiteHost.StartAsync();
        var slot = HostBridge.CreateHost(HostingMode.External, site + "\\", "/calls", "tests-" + Guid.NewGuid().ToString("N"), null, null, null, out _)!;

        // a call as ASP.NET leaves it once it has ended the request, which it waits for: on its way out
        Assert.True(slot.TryEnter());
        HostBridge.StopHost(slot);
        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.False(slot.Unloaded.IsCompleted, "The AppDomain unloaded with a call into it still under way.");

        // which calls into the AppDomain, and would end the process if that had gone
        slot.Exit();
        await WaitUntilAsync(() => slot.Unloaded.IsCompleted, "The AppDomain did not unload");
    }

    static async Task WaitUntilAsync(Func<bool> condition, string failure)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(30))
                Assert.Fail(failure + " within 30 seconds.");

            await Task.Delay(50);
        }
    }

}
