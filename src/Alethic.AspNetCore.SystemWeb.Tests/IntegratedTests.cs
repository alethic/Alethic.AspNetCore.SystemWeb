using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// An application integrated into its host, with <c>MapIntegratedSystemWeb</c>: what it finds in the host's AppDomain,
/// that it never recycles, and how it starts and ends. Each runs in a process of its own.
/// </summary>
public sealed class IntegratedTests : IDisposable
{

    /// <summary>
    /// Says in <c>App_Data/events.txt</c> what ASP.NET and the runtime tell the application as it ends.
    /// </summary>
    const string Events = """
        <%@ Application Language="C#" %>
        <script runat="server">
            static void Say(string line) { lock (typeof(HttpRuntime)) System.IO.File.AppendAllText(System.IO.Path.Combine(HttpRuntime.AppDomainAppPath, "App_Data", "events.txt"), line + "\n"); }
            void Application_Start() { Say("Application_Start"); AppDomain.CurrentDomain.DomainUnload += (s, e) => Say("DomainUnload"); System.Web.Hosting.HostingEnvironment.RegisterObject(new Registered()); }
            void Application_End() { Say("Application_End"); }
            class Registered : System.Web.Hosting.IRegisteredObject { public void Stop(bool immediate) { Say("Stop"); System.Web.Hosting.HostingEnvironment.UnregisterObject(this); } }
        </script>
        """;

    readonly string site = SiteHost.CopySite();

    public void Dispose() => SiteHost.Delete(site);

    void Write(string file, string content)
    {
        var path = Path.Combine(site, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    void Configure(string before, string after)
    {
        var config = File.ReadAllText(Path.Combine(site, "web.config"));
        Assert.Contains(before, config);
        Write("web.config", config.Replace(before, after));
    }

    string[] ReadEvents() => File.ReadAllLines(Path.Combine(site, "App_Data", "events.txt"));

    static string Value(string lines, string name) => lines.Split('\n').Single(l => l.StartsWith(name + ": ", StringComparison.Ordinal)).Substring(name.Length + 2);

    [Fact]
    public async Task The_application_finds_what_it_would_in_an_AppDomain_of_its_own()
    {
        Configure("<httpRuntime targetFramework=\"4.8\" />", "<httpRuntime targetFramework=\"4.7.2\" defaultRegexMatchTimeout=\"00:00:07\" />");
        Configure("</appSettings>", "<add key=\"AppContext.SetSwitch:Switch.Test\" value=\"true\" /></appSettings>");

        string external, integrated;
        await using (var process = await IntegratedSiteProcess.StartAsync(site, IntegratedSite.External))
            external = await process.Client.GetStringAsync("/AppDomain.ashx");
        await using (var process = await IntegratedSiteProcess.StartAsync(site))
            integrated = await process.Client.GetStringAsync("/AppDomain.ashx");

        Assert.Equal("False", Value(external, "Default"));
        Assert.Equal("True", Value(integrated, "Default"));
        Assert.Equal("someone", Value(integrated, "Principal"));
        Assert.Equal("00:00:07", Value(integrated, "RegexTimeout"));
        Assert.Equal("True", Value(integrated, "Switch.Test"));

        // what can only differ: the AppDomain's folder, its file and the runtime's version are the host's, and its name is
        // part of where ASP.NET keeps what it compiles
        var differs = new[] { "Default: ", "RuntimeTargetFramework: ", "BaseDirectory: ", "ConfigurationFile: ", "CodegenDir: " };
        string Same(string lines) => string.Join("\n", lines.Split('\n').Where(l => !differs.Any(d => l.StartsWith(d, StringComparison.Ordinal))));
        Assert.Equal(Same(external), Same(integrated));
    }

    /// <summary>
    /// It runs on a thread of its own, but in the context of the host's request.
    /// </summary>
    [Fact]
    public async Task What_the_host_has_for_its_request_reaches_the_application()
    {
        await using var process = await IntegratedSiteProcess.StartAsync(site);
        for (var i = 0; i < 3; i++)
        {
            var text = await process.Client.GetStringAsync($"/Thread.ashx/{i}");
            Assert.Equal($"/Thread.ashx/{i}", Value(text, "fromHost"));
            Assert.Equal("False", Value(text, "isThreadPoolThread"));
        }
    }

    [Fact]
    public async Task Large_bodies_and_files_go_through_it_too()
    {
        var bytes = new byte[3_000_000];
        new Random(1).NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(site, "App_Data", "file.bin"), bytes);
        await using var process = await IntegratedSiteProcess.StartAsync(site);

        using var upload = await process.Client.PostAsync("/Upload.ashx?how=bufferless", new ByteArrayContent(bytes));
        using var hash = SHA1.Create();
        Assert.Equal(BitConverter.ToString(hash.ComputeHash(bytes)), Value(await upload.Content.ReadAsStringAsync(), "hash"));

        var download = await process.Client.GetByteArrayAsync("/Download.ashx?file=file.bin&how=transmit&then=delete");
        Assert.True(bytes.SequenceEqual(download.Skip("before".Length).Take(bytes.Length)));
        Assert.Equal("before".Length + bytes.Length + "after".Length, download.Length);
        Assert.False(File.Exists(Path.Combine(site, "App_Data", "file.bin")));
    }

    [Fact]
    public async Task Registered_it_may_be_mapped_at_several_paths()
    {
        await using var process = await IntegratedSiteProcess.StartAsync(site, IntegratedSite.Registered);

        foreach (var path in new[] { "/shop", "/tenants/blue" })
        {
            Assert.Equal("True", Value(await process.Client.GetStringAsync(path + "/AppDomain.ashx"), "Default"));

            var text = await process.Client.GetStringAsync(path + "/Echo.aspx?x=1");
            Assert.Equal("/shop/Echo.aspx?x=1", Value(text, "rawUrl"));
            Assert.Equal(path, Value(text, "header[X-Forwarded-Prefix]"));
        }
    }

    [Fact]
    public async Task It_serves_on_through_changes_that_recycle_an_AppDomain()
    {
        Write("Global.asax", Events);
        await using var process = await IntegratedSiteProcess.StartAsync(site);
        var before = await process.Client.GetStringAsync("/AppDomain.ashx");

        Configure("hello from web.config", "changed");
        Write("bin/new.txt", "new");
        Write("Global.asax", Events + " ");
        await Task.Delay(TimeSpan.FromSeconds(5));

        // not one recycle, and nothing of the change
        Assert.Equal(before, await process.Client.GetStringAsync("/AppDomain.ashx"));
        Assert.Equal(new[] { "Application_Start" }, ReadEvents());
        Assert.DoesNotContain("unloading", process.Output);
    }

    /// <summary>
    /// ASP.NET's output cache has a file's length and path, not its bytes, and counts on being told when the file changes.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Static_files_are_served_as_they_are(bool requestAtStart)
    {
        if (requestAtStart)
            StaticFileChanges.RequestAtStart(site);

        await using var process = await IntegratedSiteProcess.StartAsync(site);
        if (requestAtStart)
            StaticFileChanges.AssertRequestedAtStart(site);

        await StaticFileChanges.AreServedAsync(process.Client, "/", site);
    }

    [Fact]
    public async Task It_may_stop_watching_its_folders_itself()
    {
        FolderDeletions.Ignore(site);
        await using var process = await IntegratedSiteProcess.StartAsync(site);

        Assert.Equal(FolderDeletions.Started, await process.Client.GetStringAsync("/" + FolderDeletions.Page));
    }

    [Fact]
    public async Task Stopping_the_host_ends_the_application_as_an_unload_would()
    {
        Write("Global.asax", Events);
        await using var process = await IntegratedSiteProcess.StartAsync(site);
        await process.Client.GetStringAsync("/AppDomain.ashx");

        await process.StopAsync();

        Assert.Equal(new[] { "Application_Start", "Stop", "Application_End", "DomainUnload" }, ReadEvents());
        Assert.Matches(@"ASP\.NET for / at .* stopped in \d+ ms\.", process.Output);
        Assert.Contains(IntegratedSite.Stopped, process.Output);
        Assert.DoesNotContain("Critical", process.Output);
        Assert.DoesNotContain("Error", process.Output);
    }

    [Fact]
    public async Task Stopping_the_host_waits_for_a_running_request()
    {
        Write("Slow.ashx", "<%@ WebHandler Language=\"C#\" Class=\"Slow\" %> public class Slow : System.Web.IHttpHandler { public bool IsReusable { get { return false; } } public void ProcessRequest(System.Web.HttpContext c) { System.IO.File.WriteAllText(c.Server.MapPath(\"~/App_Data/slow.txt\"), \"\"); System.Threading.Thread.Sleep(3000); c.Response.Write(\"done\"); } }");
        Write("Global.asax", Events);
        await using var process = await IntegratedSiteProcess.StartAsync(site);
        var response = process.Client.GetStringAsync("/Slow.ashx");
        while (!File.Exists(Path.Combine(site, "App_Data", "slow.txt")) && !response.IsCompleted)
            await Task.Delay(50);

        var exit = process.StopAsync();

        Assert.Equal("done", await response);
        await exit;
        Assert.Equal("DomainUnload", ReadEvents().Last());
    }

    [Fact]
    public async Task An_application_that_unloads_its_AppDomain_stops_the_host()
    {
        Write("Global.asax", Events);
        Write("Unload.ashx", "<%@ WebHandler Language=\"C#\" Class=\"Unload\" %> public class Unload : System.Web.IHttpHandler { public bool IsReusable { get { return false; } } public void ProcessRequest(System.Web.HttpContext c) { System.Web.HttpRuntime.UnloadAppDomain(); c.Response.Write(\"unloading\"); } }");
        await using var process = await IntegratedSiteProcess.StartAsync(site);

        Assert.Equal("unloading", await process.Client.GetStringAsync("/Unload.ashx"));

        await process.ExitsAsync(0);
        Assert.Equal(new[] { "Application_Start", "Stop", "Application_End", "DomainUnload" }, ReadEvents());
        Assert.Contains("Critical: The ASP.NET application for / at", process.Output);
        Assert.Contains(IntegratedSite.Stopped, process.Output);
    }

    [Fact]
    public async Task An_application_that_cannot_start_fails_the_mapping()
    {
        Write("web.config", "<configuration><not closed");
        await using var process = await IntegratedSiteProcess.StartAsync(site);

        await process.ExitsAsync(1);
        Assert.Contains(IntegratedSite.Failed + "ASP.NET could not initialize the application", process.Output);
        Assert.Contains("web.config", process.Output);
    }

    [Fact]
    public async Task An_application_that_cannot_start_on_its_first_request_stops_the_host()
    {
        Write("web.config", "<configuration><not closed");
        await using var process = await IntegratedSiteProcess.StartAsync(site, IntegratedSite.Lazy);

        using (var response = await process.Client.GetAsync("/AppDomain.ashx"))
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        await process.ExitsAsync(0);
        Assert.Contains("Critical: ", process.Output);
        Assert.Contains(IntegratedSite.Stopped, process.Output);
    }

    [Fact]
    public async Task An_application_whose_start_up_unloads_its_AppDomain_fails_the_mapping()
    {
        Write("App_Code/Start.cs", "public static class Start { public static void AppInitialize() { System.Web.HttpRuntime.UnloadAppDomain(); } }");
        await using var process = await IntegratedSiteProcess.StartAsync(site);

        await process.ExitsAsync(1);
        Assert.Contains(IntegratedSite.Failed + "The ASP.NET application for / at", process.Output);
    }

    [Theory]
    [InlineData("<trust level=\"Medium\" />", "Medium trust")]
    [InlineData("<caching><cache defaultProvider=\"Mine\"><providers><add name=\"Mine\" type=\"Mine\" /></providers></cache></caching>", "cache provider Mine")]
    public async Task What_only_an_AppDomain_of_its_own_can_give_is_refused(string config, string reason)
    {
        Configure("<customErrors mode=\"Off\" />", "<customErrors mode=\"Off\" />" + config);
        await using var process = await IntegratedSiteProcess.StartAsync(site);

        await process.ExitsAsync(1);
        Assert.Contains(reason, process.Output);
    }

    [Fact]
    public async Task It_is_the_only_application_of_its_process()
    {
        await using var process = await IntegratedSiteProcess.StartAsync(site, IntegratedSite.Twice);

        await process.ExitsAsync(1);
        Assert.Contains(IntegratedSite.Failed + "The process has started an integrated application", process.Output);
    }

    [Fact]
    public async Task It_does_not_start_beside_another()
    {
        await using var other = await SiteHost.StartAsync();

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => SiteHost.StartAsync((app, folder) => app.MapIntegratedSystemWeb("/", folder)));

        Assert.Contains("must be the only", e.Message);
    }

    [Fact]
    public async Task It_reads_its_web_config_though_the_host_has_read_its_own()
    {
        await using var process = await IntegratedSiteProcess.StartAsync(site, IntegratedSite.UseConfiguration);

        Assert.Contains("CONFIGURATION ", process.Output);
        Assert.Equal("hello from web.config", Value(await process.Client.GetStringAsync("/AppDomain.ashx"), "Greeting"));
    }

    /// <summary>
    /// The application's code is in the host's executable, and its folder has only pages and <c>web.config</c>, as when one
    /// project has both.
    /// </summary>
    [Fact]
    public async Task Its_code_may_be_compiled_into_the_host()
    {
        Directory.Delete(Path.Combine(site, "bin"), true);
        Write("Global.asax", "<%@ Application Inherits=\"Alethic.AspNetCore.SystemWeb.Tests.OneProject.Global\" %>");
        Write("Compiled.aspx", "<%@ Page Language=\"C#\" Inherits=\"Alethic.AspNetCore.SystemWeb.Tests.OneProject.CompiledPage\" %><%@ Register TagPrefix=\"uc\" TagName=\"Part\" Src=\"~/Part.ascx\" %><html><body><form runat=\"server\"><asp:Label ID=\"Text\" runat=\"server\" />; <one:CompiledControl runat=\"server\" />; <uc:Part runat=\"server\" /></form></body></html>");
        Write("Part.ascx", "<%@ Control Language=\"C#\" Inherits=\"Alethic.AspNetCore.SystemWeb.Tests.OneProject.CompiledUserControl\" %><%= Said %>");
        Configure("<customErrors mode=\"Off\" />", "<customErrors mode=\"Off\" /><pages><controls><add tagPrefix=\"one\" namespace=\"Alethic.AspNetCore.SystemWeb.Tests.OneProject\" assembly=\"Alethic.AspNetCore.SystemWeb.Tests\" /></controls></pages>");
        Configure("<httpHandlers>", "<httpHandlers><add path=\"compiled.axd\" verb=\"*\" type=\"Alethic.AspNetCore.SystemWeb.Tests.OneProject.CompiledHandler\" />");

        await using var process = await IntegratedSiteProcess.StartAsync(site);

        var page = await process.Client.GetStringAsync("/Compiled.aspx");
        Assert.Contains("set by the code-behind", page);
        Assert.Contains("rendered by the control", page);
        Assert.Contains("said by the user control", page);
        Assert.Equal("PreApplicationStart: True, Application_Start: True", await process.Client.GetStringAsync("/compiled.axd"));
    }

    /// <summary>
    /// A page has the library's constant compiled into it, so only compiling it again brings the new one.
    /// </summary>
    [Fact]
    public async Task Pages_are_compiled_again_when_an_assembly_of_the_host_has_changed()
    {
        var executable = CopyHost();
        var work = Path.Combine(site, "App_Data", "work");
        Write("Const.ashx", "<%@ WebHandler Language=\"C#\" Class=\"Handler\" %> public class Handler : System.Web.IHttpHandler { public bool IsReusable { get { return false; } } public void ProcessRequest(System.Web.HttpContext c) { c.Response.Write(Extra.Text + \" \" + GetType().Assembly.Location); } }");

        async Task<string> ServeWith(string text)
        {
            var library = Path.Combine(Path.GetDirectoryName(executable)!, "Extra.dll");
            if (text.Length > 0)
                File.Copy(Compiler.Compile(work, text, "Extra", $"public class Extra {{ public const string Text = \"{text}\"; }}"), library, true);

            await using var process = await IntegratedSiteProcess.StartFromAsync(executable, site);
            var answer = await process.Client.GetStringAsync("/Const.ashx");
            await process.StopAsync();
            return answer;
        }

        var first = await ServeWith("first");
        Assert.StartsWith("first ", first);

        // unchanged, what it compiled is used again
        Assert.Equal(first, await ServeWith(""));
        Assert.StartsWith("second ", await ServeWith("second"));
    }

    [Fact]
    public async Task The_host_has_the_say_over_an_assembly_the_site_has_in_bin_too()
    {
        var executable = CopyHost();
        var work = Path.Combine(site, "App_Data", "work");
        File.Copy(Compiler.Compile(work, "host", "Extra", "public class Extra { public static string Text = \"the host's\"; }"), Path.Combine(Path.GetDirectoryName(executable)!, "Extra.dll"));
        File.Copy(Compiler.Compile(work, "site", "Extra", "public class Extra { public static string Text = \"the site's\"; }"), Path.Combine(site, "bin", "Extra.dll"));
        Write("Extra.ashx", "<%@ WebHandler Language=\"C#\" Class=\"Handler\" %> public class Handler : System.Web.IHttpHandler { public bool IsReusable { get { return false; } } public void ProcessRequest(System.Web.HttpContext c) { c.Response.Write(Extra.Text); } }");

        await using var process = await IntegratedSiteProcess.StartFromAsync(executable, site);

        Assert.Equal("the host's", await process.Client.GetStringAsync("/Extra.ashx"));
    }

    [Fact]
    public async Task An_assembly_only_the_site_has_fails_the_mapping()
    {
        File.Copy(Compiler.Compile(Path.Combine(site, "App_Data", "work"), "site", "OnlyTheSites", "public class Extra { }"), Path.Combine(site, "bin", "OnlyTheSites.dll"));

        await using var process = await IntegratedSiteProcess.StartAsync(site);

        await process.ExitsAsync(1);
        Assert.Contains("OnlyTheSites", process.Output);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("host", true)]
    [InlineData("bin/Debug/net48", false)]
    public async Task It_never_serves_the_folder_of_the_host(string below, bool refused)
    {
        var executable = CopyHost(Path.Combine(site, below));

        await using var process = await IntegratedSiteProcess.StartFromAsync(executable, site);

        if (refused)
        {
            await process.ExitsAsync(1);
            Assert.Contains("has the host's own folder", process.Output);
            return;
        }

        using var response = await process.Client.GetAsync($"/{below}/{Path.GetFileName(executable)}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Default: True", await process.Client.GetStringAsync("/AppDomain.ashx"));
    }

    /// <summary>
    /// Copies this suite's executable and what it needs, and returns the copy of the executable.
    /// </summary>
    string CopyHost(string? to = null)
    {
        to ??= Path.Combine(site, "App_Data", "host");
        var from = Path.GetDirectoryName(IntegratedSiteProcess.Executable)!;
        foreach (var folder in new[] { "", "systemweb" })
        {
            Directory.CreateDirectory(Path.Combine(to, folder));
            foreach (var file in Directory.GetFiles(Path.Combine(from, folder)))
                File.Copy(file, Path.Combine(to, folder, Path.GetFileName(file)), true);
        }

        return Path.Combine(to, Path.GetFileName(IntegratedSiteProcess.Executable));
    }

}
