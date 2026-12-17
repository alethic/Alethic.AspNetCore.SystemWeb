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
/// Changes to the site while it is served. Each test has its own copy.
/// </summary>
public sealed class RecycleTests
{

    [Fact]
    public async Task EditedPageIsRecompiledInTheSameAppDomain()
    {
        await using var host = await SiteHost.StartAsync();
        var before = await host.Client.GetStringAsync("/Recompile.aspx");

        var file = Path.Combine(host.SitePath, "Recompile.aspx");
        File.WriteAllText(file, File.ReadAllText(file).Replace("ORIGINAL", "EDITED"));

        var after = await WaitForAsync(host, "/Recompile.aspx", text => Lines.Get(text, "marker") == "EDITED");

        Assert.Equal(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
    }

    [Fact]
    public async Task EditedWebConfigMovesRequestsToANewAppDomainWithoutFailures()
    {
        await using var host = await SiteHost.StartAsync();
        var before = await host.Client.GetStringAsync("/Echo.aspx");

        var file = Path.Combine(host.SitePath, "web.config");
        File.WriteAllText(file, File.ReadAllText(file).Replace("hello from web.config", "edited"));

        // concurrent requests while ASP.NET notices, unloads and the library creates the next AppDomain
        var failed = 0;
        for (var burst = 0; burst < 5; burst++)
        {
            var statuses = await Task.WhenAll(Enumerable.Range(0, 50).Select(async _ =>
            {
                try
                {
                    return (await host.Client.GetAsync("/Ping.ashx")).StatusCode;
                }
                catch (HttpRequestException)
                {
                    return (HttpStatusCode)0;
                }
            }));

            failed += statuses.Count(s => s != HttpStatusCode.OK);
        }

        var after = await WaitForAsync(host, "/Echo.aspx", text => Lines.Get(text, "greeting") == "edited");

        Assert.Equal(0, failed);
        Assert.NotEqual(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
    }

    [Fact]
    public async Task RecycledApplicationKeepsItsAppIdAndCodegenFolder()
    {
        await using var host = await SiteHost.StartAsync();
        var before = await host.Client.GetStringAsync("/Echo.aspx");

        var file = Path.Combine(host.SitePath, "web.config");
        File.WriteAllText(file, File.ReadAllText(file).Replace("hello from web.config", "edited"));

        var after = await WaitForAsync(host, "/Echo.aspx", text => Lines.Get(text, "greeting") == "edited");

        // a new AppDomain under the application's one app ID, as under IIS, so ASP.NET reuses what it compiled before
        Assert.NotEqual(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
        Assert.Equal(Lines.Get(before, "appId"), Lines.Get(after, "appId"));
        Assert.Equal(Lines.Get(before, "codegenDir"), Lines.Get(after, "codegenDir"));
    }

    [Fact]
    public async Task StaticFilesAreServedAsTheyAreInASiteThatTurnsFileWatchingOff()
    {
        var site = SiteHost.CopySite();
        try
        {
            var file = Path.Combine(site, "web.config");
            File.WriteAllText(file, File.ReadAllText(file).Replace("<httpRuntime ", "<httpRuntime fcnMode=\"Disabled\" "));
            await using var host = await SiteHost.StartAsync((app, _) => app.MapSystemWeb("/", site));

            await StaticFileChanges.AreServedAsync(host.Client, "/", site);
        }
        finally
        {
            SiteHost.Delete(site);
        }
    }

    [Fact]
    public async Task RequestRunningInTheOldAppDomainCompletes()
    {
        await using var host = await SiteHost.StartAsync();
        var before = await host.Client.GetStringAsync("/Echo.aspx");

        // runs synchronously on the calling thread for its whole length: a call into the AppDomain stays open
        using var longClient = host.CreateClient();
        var running = longClient.GetStringAsync("/Chunked.ashx?count=8&delay=300");
        await Task.Delay(500);

        var file = Path.Combine(host.SitePath, "web.config");
        File.WriteAllText(file, File.ReadAllText(file).Replace("hello from web.config", "edited"));

        var after = await WaitForAsync(host, "/Echo.aspx", text => Lines.Get(text, "greeting") == "edited");
        var text = await running;

        Assert.NotEqual(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
        Assert.Equal(8, text.Split('\n').Count(l => l.StartsWith("chunk ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task FolderRedirectEscapesTheFolderName()
    {
        await using var host = await SiteHost.StartAsync();
        Directory.CreateDirectory(Path.Combine(host.SitePath, "\u00DCber"));
        Directory.CreateDirectory(Path.Combine(host.SitePath, "C#"));
        Directory.CreateDirectory(Path.Combine(host.SitePath, "a%41"));

        // a header value is ASCII, an unescaped '#' would start a fragment, and an unescaped %41 would be an A
        var umlaut = await host.Client.GetAsync("/%C3%9Cber?x=1");
        Assert.Equal(HttpStatusCode.MovedPermanently, umlaut.StatusCode);
        Assert.Equal("/%C3%9Cber/?x=1", umlaut.Headers.Location?.OriginalString);

        var hash = await host.Client.GetAsync("/C%23");
        Assert.Equal(HttpStatusCode.MovedPermanently, hash.StatusCode);
        Assert.Equal("/C%23/", hash.Headers.Location?.OriginalString);

        var percent = await host.Client.GetAsync("/a%2541");
        Assert.Equal(HttpStatusCode.MovedPermanently, percent.StatusCode);
        Assert.Equal("/a%2541/", percent.Headers.Location?.OriginalString);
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

}
