using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Where an application is mapped, starting it, and stopping it.
/// </summary>
[Collection(typeof(SerialCollection))]
public sealed class HostingTests
{

    /// <summary>
    /// App_Code whose <c>AppInitialize</c>, which ASP.NET calls while it creates the AppDomain, writes
    /// <c>App_Data\started</c>, then waits while <c>App_Data\hold</c> exists; <c>App_Data\unloaded</c> follows when
    /// the AppDomain unloads.
    /// </summary>
    const string HoldingAppInitialize = @"
using System;
using System.IO;
using System.Threading;
using System.Web;

public static class Hold
{
    public static void AppInitialize()
    {
        string data = Path.Combine(HttpRuntime.AppDomainAppPath, ""App_Data"");
        AppDomain.CurrentDomain.DomainUnload += delegate
        {
            try
            {
                File.WriteAllText(Path.Combine(data, ""unloaded""), """");
            }
            catch
            {
            }
        };

        File.WriteAllText(Path.Combine(data, ""started""), """");
        while (File.Exists(Path.Combine(data, ""hold"")))
            Thread.Sleep(50);
    }
}
";

    /// <summary>
    /// A <c>Global.asax</c> whose <c>Application_End</c>, which ASP.NET runs just before it unloads the AppDomain, adds
    /// the AppDomain's ID to <c>App_Data\ended.txt</c>. Not part of the test site: every AppDomain would compile it
    /// while it is created, and AppDomains are created one at a time.
    /// </summary>
    const string EndingGlobalAsax = @"<%@ Application Language=""C#"" %>
<%@ Import Namespace=""System.IO"" %>
<script runat=""server"">

    void Application_End(object sender, EventArgs e)
    {
        try
        {
            File.AppendAllText(Path.Combine(HttpRuntime.AppDomainAppPath, ""App_Data"", ""ended.txt""), HttpRuntime.AppDomainId + ""\n"");
        }
        catch
        {
            // the site's folder may be gone; nothing here may fail the shutdown
        }
    }

</script>
";

    [Fact]
    public async Task ApplicationServesAtItsVirtualPath()
    {
        await using var host = await SiteHost.StartAsync("/legacy");

        var text = await host.Client.GetStringAsync("/legacy/Echo.aspx/extra?a=1");
        Assert.Equal("/legacy/Echo.aspx/extra", Lines.Get(text, "path"));
        Assert.Equal("/legacy/Echo.aspx", Lines.Get(text, "filePath"));
        Assert.Equal("/extra", Lines.Get(text, "pathInfo"));
        Assert.Equal("1", Lines.Get(text, "query[a]"));

        var root = await host.Client.GetAsync("/legacy/");
        Assert.Equal(HttpStatusCode.OK, root.StatusCode);
        Assert.Contains("__VIEWSTATE", await root.Content.ReadAsStringAsync());

        // the application's own URL, like a folder's, ends with a slash
        var bare = await host.Client.GetAsync("/legacy");
        Assert.Equal(HttpStatusCode.MovedPermanently, bare.StatusCode);
        Assert.Equal("/legacy/", bare.Headers.Location?.OriginalString);
        Assert.Equal("/legacy/?x=1", (await host.Client.GetAsync("/legacy?x=1")).Headers.Location?.OriginalString);

        var redirect = await host.Client.GetAsync("/legacy/Redirect.aspx");
        Assert.Equal("/legacy/Echo.aspx?from=redirect", redirect.Headers.Location?.OriginalString);

        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/Echo.aspx")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/legacy/bin/Alethic.AspNetCore.SystemWeb.Shim.dll")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/legacy/bin%5CAlethic.AspNetCore.SystemWeb.Shim.dll")).StatusCode);
    }

    [Fact]
    public async Task PathInfoSplitsOnlyBelowTheApplicationsPath()
    {
        // ASP.NET's own web.config maps *.svc; the application's path names no handler
        await using var host = await SiteHost.StartAsync("/legacy.svc/app");

        var text = await host.Client.GetStringAsync("/legacy.svc/app/Echo.aspx/extra");
        Assert.Equal("/legacy.svc/app/Echo.aspx", Lines.Get(text, "filePath"));
        Assert.Equal("/extra", Lines.Get(text, "pathInfo"));
    }

    [Fact]
    public async Task StoppingUnloadsPromptly()
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            // before the application starts, so its first AppDomain has it
            File.WriteAllText(Path.Combine(options.PhysicalPath, "Global.asax"), EndingGlobalAsax);
        });

        var appDomain = Lines.Get(await host.Client.GetStringAsync("/Echo.aspx"), "appDomain")?.Split(' ')[1];
        Assert.NotNull(appDomain);

        var stopwatch = Stopwatch.StartNew();
        await host.StopAsync();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Stopping took {stopwatch.Elapsed}.");

        // Application_End runs just before the AppDomain unloads: its line is there now only if stopping waited
        var ended = Path.Combine(host.SitePath, "App_Data", "ended.txt");
        Assert.True(File.Exists(ended), "Application_End had not run when stopping returned.");
        Assert.Contains(appDomain, File.ReadAllLines(ended));
    }

    [Fact]
    public async Task StoppingDoesNotWaitOutAnAppDomainStillBeingCreated()
    {
        var timeout = TimeSpan.FromSeconds(2);
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            options.StartImmediately = false;
            options.ShutdownTimeout = timeout;
        }, shutdownTimeout: timeout);

        var hold = Path.Combine(host.SitePath, "App_Data", "hold");
        var started = Path.Combine(host.SitePath, "App_Data", "started");
        var unloaded = Path.Combine(host.SitePath, "App_Data", "unloaded");
        File.WriteAllText(hold, "");
        Directory.CreateDirectory(Path.Combine(host.SitePath, "App_Code"));
        File.WriteAllText(Path.Combine(host.SitePath, "App_Code", "Hold.cs"), HoldingAppInitialize);

        // the first request creates the AppDomain, which AppInitialize then holds up
        var request = host.Client.GetAsync("/Ping.ashx");
        var stopped = false;
        try
        {
            Assert.True(await WaitUntilAsync(() => File.Exists(started) || request.IsCompleted, TimeSpan.FromSeconds(60)), "AppInitialize did not start within 60 seconds.");
            Assert.False(request.IsCompleted, "The request ended before AppInitialize started.");

            // the server's timeout for the request, then the application's: seconds, not as long as AppInitialize takes
            var stopping = host.StopAsync();
            stopped = await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromSeconds(20))) == stopping;
            if (stopped)
                await stopping;
        }
        finally
        {
            // AppInitialize returns, and the AppDomain it held up unloads once created; nothing in the folder may
            // change before that, and disposing the host deletes it
            File.Delete(hold);
            if (File.Exists(started))
                await WaitUntilAsync(() => File.Exists(unloaded), TimeSpan.FromSeconds(30));
        }

        Assert.True(stopped, "Stopping waited for the AppDomain being created.");
        Assert.True(File.Exists(unloaded), "The AppDomain created after stopping did not unload within 30 seconds.");

        try
        {
            await request;
        }
        catch (HttpRequestException)
        {
            // the server closed the connection as it stopped
        }
    }

    [Fact]
    public async Task ApplicationThatCannotStartFailsAtStartup()
    {
        var log = new LogCapture();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SiteHost.StartAsync(configure: options =>
        {
            // before the application starts: App_Code that doesn't compile
            Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "App_Code"));
            File.WriteAllText(Path.Combine(options.PhysicalPath, "App_Code", "Broken.cs"), "public static class Broken { public static void Run() { Undefined(); } }");
        }, log: log));

        Assert.Contains("could not initialize", error.Message);

        // the log has ASP.NET's error, and tells of no request: none ever reaches the application
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error", StringComparison.Ordinal) && entry.Contains("CS0103"));
        Assert.DoesNotContain(log.Entries, entry => entry.Contains("requests"));
    }

    [Fact]
    public async Task ApplicationWhoseWebConfigDoesNotParseFailsAtStartup()
    {
        var log = new LogCapture();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SiteHost.StartAsync(configure: options =>
        {
            // before the application starts: an unclosed element, so the AppDomain fails before ASP.NET has looked in bin
            var file = Path.Combine(options.PhysicalPath, "web.config");
            File.WriteAllText(file, File.ReadAllText(file).Replace("</system.web>", ""));
        }, log: log));

        Assert.Contains("Creating the ASP.NET AppDomain", error.Message);

        // the log has the failure, and tells of no request: none ever reaches the application
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error", StringComparison.Ordinal) && entry.Contains("Creating the ASP.NET AppDomain"));
        Assert.DoesNotContain(log.Entries, entry => entry.Contains("requests"));
    }

    /// <summary>
    /// Waits for <paramref name="condition"/>, up to <paramref name="timeout"/>; returns whether it came true.
    /// </summary>
    static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > timeout)
                return false;

            await Task.Delay(50);
        }

        return true;
    }

}
