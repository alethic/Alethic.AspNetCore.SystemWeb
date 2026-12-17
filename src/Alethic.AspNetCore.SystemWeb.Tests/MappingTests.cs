using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Several applications on one pipeline, the branch that serves a path that is not canonical, and the mappings
/// <c>MapSystemWeb</c> refuses before it starts anything: one that no request could reach, and one without a folder.
/// </summary>
public sealed class MappingTests
{

    [Fact]
    public async Task NestedPathMappedBeforeItsParentGetsItsRequests()
    {
        var nested = SiteHost.CopySite();
        File.WriteAllText(Path.Combine(nested, "which.txt"), "nested");
        try
        {
            await using (var host = await SiteHost.StartAsync((app, site) =>
            {
                File.WriteAllText(Path.Combine(site, "which.txt"), "root");
                app.MapSystemWeb("/legacy", nested, OnFirstRequest);
                app.MapSystemWeb("/", site, OnFirstRequest);
            }))
            {
                // static files, which ASP.NET needn't compile
                Assert.Equal("nested", await host.Client.GetStringAsync("/legacy/which.txt"));
                Assert.Equal("root", await host.Client.GetStringAsync("/which.txt"));
            }
        }
        finally
        {
            SiteHost.Delete(nested);
        }
    }

    [Fact]
    public async Task PathThatIsNotCanonicalIsServedInTheBranchThatTookIt()
    {
        var nested = SiteHost.CopySite();
        File.WriteAllText(Path.Combine(nested, "which.txt"), "nested");
        try
        {
            await using (var host = await SiteHost.StartAsync((app, site) =>
            {
                // as under IIS, the nested path is also a folder of the parent's, whose which.txt the parent would serve
                Directory.CreateDirectory(Path.Combine(site, "legacy"));
                File.WriteAllText(Path.Combine(site, "legacy", "which.txt"), "root");
                app.MapSystemWeb("/legacy", nested, OnFirstRequest);
                app.MapSystemWeb("/", site, OnFirstRequest);
            }))
            {
                // Map("/legacy") takes these, on the path as Kestrel decoded it, and the nested application serves the
                // canonical path below it
                foreach (var target in new[] { "/legacy//which.txt", "/legacy/x/..%5Cwhich.txt", "/legacy/.%5Cwhich.txt" })
                    Assert.Equal("nested", await GetStringAsync(host, target));

                // it takes none of these: / does, and serves them as its own /legacy/which.txt. IIS too serves
                // //legacy/which.txt from the root application, as HTTP.sys leaves the empty segment, which ASP.NET drops
                foreach (var target in new[] { "/legacy%5Cwhich.txt", "//legacy/which.txt", "/x/..%5Clegacy/which.txt" })
                    Assert.Equal("root", await GetStringAsync(host, target));

                // the nested application gets the canonical path below its own, the method, and the raw URL as sent
                foreach (var method in new[] { "GET", "POST" })
                {
                    var response = await RawHttp.SendAsync(host.Address, method, "/legacy//Echo.aspx/extra?a=1", method == "POST" ? "alpha=1" : null);
                    var text = Encoding.UTF8.GetString(response.Body);
                    Assert.Equal(200, response.Status);
                    Assert.Equal(method, Lines.Get(text, "method"));
                    Assert.Equal("/legacy/Echo.aspx/extra", Lines.Get(text, "path"));
                    Assert.Equal("/legacy/Echo.aspx", Lines.Get(text, "filePath"));
                    Assert.Equal("/extra", Lines.Get(text, "pathInfo"));
                    Assert.Equal("/legacy//Echo.aspx/extra?a=1", Lines.Get(text, "rawUrl"));
                    Assert.Equal(Path.Combine(nested, "Echo.aspx"), Lines.Get(text, "physicalPath"), ignoreCase: true);
                    Assert.Equal(method == "POST" ? "alpha=1" : "", Lines.Get(text, "body"));
                }
            }
        }
        finally
        {
            SiteHost.Delete(nested);
        }
    }

    /// <summary>
    /// A folder's <c>web.config</c> that lets no one in.
    /// </summary>
    const string DenyEveryone = @"<?xml version=""1.0"" encoding=""utf-8""?>
<configuration>
    <system.web>
        <authorization>
            <deny users=""*"" />
        </authorization>
    </system.web>
</configuration>
";

    [Fact]
    public async Task PathThatIsNotCanonicalMeetsTheApplicationsRulesForItsCanonicalPath()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            Directory.CreateDirectory(Path.Combine(site, "admin"));
            File.WriteAllText(Path.Combine(site, "admin", "users.txt"), "admin-marker");
            File.WriteAllText(Path.Combine(site, "admin", "web.config"), DenyEveryone);

            // a check on the path before the application, such as a host makes in place of the <system.webServer> rules
            // nothing here reads
            app.UseWhen(context => context.Request.Path.StartsWithSegments("/admin"), branch => branch.Run(context =>
            {
                context.Response.StatusCode = 403;
                return Task.CompletedTask;
            }));
            app.MapSystemWeb("/", site, OnFirstRequest);
        });

        Assert.Equal(403, (await RawHttp.GetAsync(host.Address, "/admin/users.txt")).Status);

        // the check sees these as Kestrel decoded them, and doesn't take them for /admin; ASP.NET gets /admin/users.txt,
        // and the rule in the folder's web.config refuses it
        foreach (var target in new[] { "/admin%5Cusers.txt", "//admin/users.txt", "/x/..%5Cadmin/users.txt" })
        {
            var response = await RawHttp.GetAsync(host.Address, target);
            Assert.Equal(401, response.Status);
            Assert.DoesNotContain("admin-marker", Encoding.UTF8.GetString(response.Body));
        }
    }

    [Theory]
    [InlineData("/", "/legacy")]
    [InlineData("/", "/")]
    [InlineData("/legacy", "/legacy")]
    [InlineData("/legacy", "/LEGACY")]
    [InlineData("/legacy", "/legacy/app")]
    public async Task MappingUnderOneMadeBeforeIsRefused(string first, string second)
    {
        var other = SiteHost.CopySite();
        try
        {
            // ASP.NET Core tries the mappings in order, and the first takes every request under its path
            var log = new LogCapture();
            var accepted = "";
            var error = await FailsToStartAsync<InvalidOperationException>((app, site) =>
            {
                accepted = site;
                app.MapSystemWeb(first, site, OnFirstRequest);
                app.MapSystemWeb(second, other, OnFirstRequest);
            }, log);
            Assert.Contains($"at {second}:", error.Message);
            Assert.Contains($"the one at {first},", error.Message);

            // refused before anything started: the log names each application that starts, by its folder
            Assert.Contains(log.Entries, entry => Names(entry, accepted));
            Assert.DoesNotContain(log.Entries, entry => Names(entry, other));
        }
        finally
        {
            SiteHost.Delete(other);
        }
    }

    [Fact]
    public async Task BranchMadeAfterRootIsRefused()
    {
        var other = SiteHost.CopySite();
        try
        {
            // nothing added after / gets a request, a branch of the pipeline included
            var log = new LogCapture();
            var accepted = "";
            await FailsToStartAsync<InvalidOperationException>((app, site) =>
            {
                accepted = site;
                app.MapSystemWeb("/", site, OnFirstRequest);
                app.MapWhen(context => context.Request.Headers.ContainsKey("X-Other"), branch => branch.MapSystemWeb("/", other, OnFirstRequest));
            }, log);
            await FailsToStartAsync<InvalidOperationException>((app, site) =>
            {
                app.MapSystemWeb("/", site, OnFirstRequest);
                app.Map("/other", branch => branch.MapSystemWeb("/", other, OnFirstRequest));
            }, log);

            Assert.Contains(log.Entries, entry => Names(entry, accepted));
            Assert.DoesNotContain(log.Entries, entry => Names(entry, other));
        }
        finally
        {
            SiteHost.Delete(other);
        }
    }

    [Fact]
    public async Task MappingsThatRequestsCanReachAreTaken()
    {
        var other = SiteHost.CopySite();
        try
        {
            // each of these gets requests that no mapping before it takes, so the host starts
            await using var host = await SiteHost.StartAsync((app, site) =>
            {
                // a site per host name, say: each branch has a / of its own
                app.MapWhen(context => context.Request.Headers.ContainsKey("X-Other"), branch => branch.MapSystemWeb("/", other, OnFirstRequest));

                // a nested path before its parent, and a path that only begins the same
                app.MapSystemWeb("/legacy/app", other, OnFirstRequest);
                app.MapSystemWeb("/legacy", site, OnFirstRequest);
                app.MapSystemWeb("/legacy2", other, OnFirstRequest);

                // a branch made after those has a / of its own too: only a / before it would leave it no request
                app.MapWhen(context => context.Request.Headers.ContainsKey("X-Third"), branch => branch.MapSystemWeb("/", site, OnFirstRequest));

                // a Map branch's paths are below where it branches: this /legacy is /other/legacy
                app.Map("/other", branch => branch.MapSystemWeb("/legacy", other, OnFirstRequest));

                app.MapSystemWeb("/", site, OnFirstRequest);
            });
        }
        finally
        {
            SiteHost.Delete(other);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task MappingWithoutAFolderIsRefused(string? physicalPath)
    {
        var error = await FailsToStartAsync<ArgumentException>((app, site) => app.MapSystemWeb("/", physicalPath!, OnFirstRequest));
        Assert.Equal("physicalPath", error.ParamName);
    }

    [Fact]
    public async Task ConfigureMayGiveTheFolder()
    {
        // the folder is checked once configure has run
        await using var host = await SiteHost.StartAsync((app, site) => app.MapSystemWeb("/", "", options =>
        {
            options.PhysicalPath = site;
            options.StartImmediately = false;
        }));
    }

    /// <summary>
    /// Creates no AppDomain before the first request, so a host that fails to start leaves none behind.
    /// </summary>
    static void OnFirstRequest(SystemWebApplicationOptions options) => options.StartImmediately = false;

    /// <summary>
    /// Gets <paramref name="target"/>, sent as written, and returns the body of its 200.
    /// </summary>
    static async Task<string> GetStringAsync(SiteHost host, string target)
    {
        var response = await RawHttp.GetAsync(host.Address, target);
        Assert.Equal(200, response.Status);
        return Encoding.UTF8.GetString(response.Body);
    }

    /// <summary>
    /// Whether a log entry names an application's folder.
    /// </summary>
    static bool Names(string entry, string folder) => folder.Length > 0 && entry.IndexOf(folder, StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>
    /// Asserts that a host with what <paramref name="map"/> maps fails to start with <typeparamref name="T"/>; one that
    /// starts all the same is stopped. What the host logs goes to <paramref name="log"/> if one is given.
    /// </summary>
    static Task<T> FailsToStartAsync<T>(Action<IApplicationBuilder, string> map, LogCapture? log = null) where T : Exception =>
        Assert.ThrowsAsync<T>(async () =>
        {
            await using var host = await SiteHost.StartAsync(map, log: log);
        });

}
