using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Logging;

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
    /// App_Code whose <c>AppInitialize</c>, in every AppDomain, writes <c>App_Data\created-</c> and the AppDomain's ID,
    /// waits while <c>App_Data\hold</c> exists, and then starts a shutdown that takes the AppDomain out of
    /// ApplicationManager's table before <c>CreateObject</c> returns, as start-up code that changes what ASP.NET watches
    /// would: the library lets each such AppDomain go, and tries again. <c>App_Data\unloaded-</c> and the ID follow when
    /// one unloads.
    /// </summary>
    const string HoldingLeavingAppInitialize = @"
using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Web;
using System.Web.Hosting;

public static class Leave
{
    public static void AppInitialize()
    {
        string data = Path.Combine(HttpRuntime.AppDomainAppPath, ""App_Data"");
        string id = AppDomain.CurrentDomain.Id.ToString();
        File.WriteAllText(Path.Combine(data, ""created-"" + id), """");
        AppDomain.CurrentDomain.DomainUnload += delegate
        {
            try
            {
                File.WriteAllText(Path.Combine(data, ""unloaded-"" + id), """");
            }
            catch
            {
            }
        };

        while (File.Exists(Path.Combine(data, ""hold"")))
            Thread.Sleep(50);

        object environment = typeof(HostingEnvironment).GetField(""_theHostingEnvironment"", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        ManualResetEvent locked = new ManualResetEvent(false);
        new Thread(delegate ()
        {
            lock (environment)
            {
                locked.Set();
                HttpRuntime.UnloadAppDomain();
            }
        }).Start();
        locked.WaitOne();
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
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/legacy/bin/secret.txt")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/legacy/bin%5Csecret.txt")).StatusCode);
        Assert.Equal(404, (await RawHttp.GetAsync(host.Address, "/legacy//bin/secret.txt")).Status);

        // the path below the application's is made canonical: a folder's URL without its slash goes to the canonical
        // one, and a '..' may not climb above the application
        var folder = await RawHttp.GetAsync(host.Address, "/legacy//folder?x=1");
        Assert.Equal(301, folder.Status);
        Assert.Equal("/legacy/folder/?x=1", folder.Headers["Location"]);
        Assert.Equal(400, (await RawHttp.GetAsync(host.Address, "/legacy/..%5CEcho.aspx")).Status);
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
        Assert.Contains(host.Log.Entries, entry => entry.StartsWith("Warning Alethic.AspNetCore.SystemWeb.Applications: An ASP.NET AppDomain for / at ", StringComparison.Ordinal) && entry.Contains(" was still being created after "));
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
    public async Task StoppingEndsTheAttemptsToCreateAnAppDomain()
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            options.StartImmediately = false;
            options.ShutdownTimeout = TimeSpan.FromSeconds(2);
        }, shutdownTimeout: TimeSpan.FromSeconds(1));

        var data = Path.Combine(host.SitePath, "App_Data");
        var hold = Path.Combine(data, "hold");
        File.WriteAllText(hold, "");
        Directory.CreateDirectory(Path.Combine(host.SitePath, "App_Code"));
        File.WriteAllText(Path.Combine(host.SitePath, "App_Code", "Leave.cs"), HoldingLeavingAppInitialize);

        // the first request creates an AppDomain, which AppInitialize holds up, and which then leaves ASP.NET's table as
        // it is created: the library would let it go and create another at once, a few times
        var request = host.Client.GetAsync("/static.html");
        try
        {
            Assert.True(await WaitUntilAsync(() => Directory.GetFiles(data, "created-*").Length > 0 || request.IsCompleted, TimeSpan.FromSeconds(60)), "AppInitialize did not start within 60 seconds.");
            Assert.False(request.IsCompleted, "The request ended before AppInitialize started.");

            // the application stops while that AppDomain is still being created, and waits for it only so long
            await host.StopAsync();
            Assert.Contains(host.Log.Entries, entry => entry.StartsWith("Warning", StringComparison.Ordinal) && entry.Contains("still being created"));
        }
        finally
        {
            File.Delete(hold);
        }

        // the AppDomain held up is let go once created, and the application, stopped, creates no other after it. Each
        // created is waited for to unload, then a while longer for another to appear
        var created = 0;
        var unchanged = Stopwatch.StartNew();
        var waiting = Stopwatch.StartNew();
        while (unchanged.Elapsed < TimeSpan.FromSeconds(3) || Directory.GetFiles(data, "unloaded-*").Length < created)
        {
            var count = Directory.GetFiles(data, "created-*").Length;
            if (count != created)
            {
                created = count;
                unchanged.Restart();
            }

            Assert.True(waiting.Elapsed < TimeSpan.FromSeconds(60), $"{created} AppDomain(s) created, of which {Directory.GetFiles(data, "unloaded-*").Length} unloaded, after 60 seconds.");
            await Task.Delay(100);
        }

        Assert.Equal(1, created);
        Assert.DoesNotContain(host.Log.Entries, entry => entry.Contains("times in a row"));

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

        // the log has ASP.NET's error, and says nothing of what becomes of requests: none ever reaches the application
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error", StringComparison.Ordinal) && entry.Contains("CS0103"));
        Assert.DoesNotContain(log.Records, record => record.Category == ApplicationLog.Category && record.Message.Contains("requests"));
    }

    [Fact]
    public async Task ApplicationWhoseWebConfigDoesNotParseFailsAtStartup()
    {
        var log = new LogCapture();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SiteHost.StartAsync(configure: options =>
        {
            // before the application starts: an unclosed element, which ASP.NET reports as it initializes the application
            var file = Path.Combine(options.PhysicalPath, "web.config");
            File.WriteAllText(file, File.ReadAllText(file).Replace("</system.web>", ""));
        }, log: log));

        Assert.Contains("could not initialize", error.Message);

        // the log has ASP.NET's error, and says nothing of what becomes of requests: none ever reaches the application
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error", StringComparison.Ordinal) && entry.Contains("ConfigurationErrorsException"));
        Assert.DoesNotContain(log.Records, record => record.Category == ApplicationLog.Category && record.Message.Contains("requests"));
    }

    [Theory]
    [InlineData("<trust level=\"Medium\" />", "System.Security.SecurityException")]
    [InlineData("<trust level=\"High\" legacyCasModel=\"true\" />", "System.Security.Policy.PolicyException")]
    public async Task ApplicationInPartialTrustFailsAtStartup(string trust, string refusal)
    {
        // before the application starts: partial trust, in which its AppDomain refuses the library, from outside the site's
        // folder; by the AppDomain's grant set, or in the legacy CAS model, by its policy
        var log = new LogCapture();
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => SiteHost.StartAsync(configure: options => SetTrust(options.PhysicalPath, trust), log: log));
        Assert.Contains("is in partial trust, which isn't supported", error.Message);

        // the log has the refusal, and says nothing of what becomes of requests: none ever reaches the application
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error", StringComparison.Ordinal) && entry.Contains("is in partial trust, which isn't supported: it refuses the library.") && entry.Contains(refusal));
        Assert.DoesNotContain(log.Records, record => record.Category == ApplicationLog.Category && record.Message.Contains("requests"));
    }

    [Fact]
    public async Task ApplicationInTheLegacyCasModelServesInFullTrust()
    {
        await using var host = await SiteHost.StartAsync(configure: options => SetTrust(options.PhysicalPath, "<trust level=\"Full\" legacyCasModel=\"true\" />"));

        // a handler, and a page that ASP.NET compiles, which the AppDomain's policy grants what it grants code on the machine
        Assert.Equal("pong", await host.Client.GetStringAsync("/Ping.ashx"));
        Assert.Contains("method: GET", await host.Client.GetStringAsync("/Echo.aspx"));
    }

    /// <summary>
    /// Puts <paramref name="trust"/>, a <c>trust</c> element, first in the <c>system.web</c> of the site's
    /// <c>web.config</c>.
    /// </summary>
    static void SetTrust(string site, string trust)
    {
        var file = Path.Combine(site, "web.config");
        var config = File.ReadAllText(file);
        File.WriteAllText(file, config.Insert(config.IndexOf("<system.web>", StringComparison.Ordinal) + "<system.web>".Length, trust));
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
