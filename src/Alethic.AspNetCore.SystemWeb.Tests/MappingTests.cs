using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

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
                foreach (var target in new[] { "/legacy//which.txt", "/legacy/x/..%5Cwhich.txt", "/legacy/.%5Cwhich.txt", "/legacy/%2Fwhich.txt" })
                    Assert.Equal("nested", await GetStringAsync(host, target));

                // it takes none of these: / does, and serves them as its own /legacy/which.txt, where IIS, which picks the
                // application by the canonical path, would serve them from the nested one
                foreach (var target in new[] { "/legacy%5Cwhich.txt", "//legacy/which.txt", "/x/..%5Clegacy/which.txt", "/legacy%2Fwhich.txt" })
                    Assert.Equal("root", await GetStringAsync(host, target));

                // the nested application gets the canonical path below its own, in the raw URL too, and the method
                foreach (var method in new[] { "GET", "POST" })
                {
                    var response = await RawHttp.SendAsync(host.Address, method, "/legacy//Echo.aspx/extra?a=1", method == "POST" ? "alpha=1" : null);
                    var text = Encoding.UTF8.GetString(response.Body);
                    Assert.Equal(200, response.Status);
                    Assert.Equal(method, Lines.Get(text, "method"));
                    Assert.Equal("/legacy/Echo.aspx/extra", Lines.Get(text, "path"));
                    Assert.Equal("/legacy/Echo.aspx", Lines.Get(text, "filePath"));
                    Assert.Equal("/extra", Lines.Get(text, "pathInfo"));
                    Assert.Equal("/legacy/Echo.aspx/extra?a=1", Lines.Get(text, "rawUrl"));
                    Assert.Equal(Path.Combine(nested, "Echo.aspx"), Lines.Get(text, "physicalPath"), ignoreCase: true);
                    Assert.Equal(method == "POST" ? "alpha=1" : "", Lines.Get(text, "body"));
                }

                // a URL that climbs above the root, or has too many slashes, the mapping's own among them, reaches neither
                // application, and the first gets no redirect to /legacy/
                foreach (var target in new[] { "/../legacy", "/../legacy/which.txt", "/legacy" + string.Concat(Enumerable.Repeat("/a", 256)) })
                {
                    var response = await RawHttp.GetAsync(host.Address, target);
                    Assert.Equal(400, response.Status);
                    Assert.Empty(response.Body);
                }
            }
        }
        finally
        {
            SiteHost.Delete(nested);
        }
    }

    [Fact]
    public async Task PathIsMadeCanonicalUnderAnOuterMapAndForTheApplicationAlone()
    {
        var after = new List<string>();
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            File.WriteAllText(Path.Combine(site, "which.txt"), "apps");
            app.Map("/apps", branch =>
            {
                // what the rest of the pipeline finds once the application has answered
                branch.Use(async (context, next) =>
                {
                    await next();
                    after.Add(context.Request.PathBase.Value + " " + context.Request.Path.Value);
                });
                branch.MapSystemWeb("/", site, OnFirstRequest);
            });
        });

        foreach (var target in new[] { "/apps//which.txt", "/apps/x/..%5Cwhich.txt", "/apps/%2Fwhich.txt" })
            Assert.Equal("apps", await GetStringAsync(host, target));

        // the application gets them at its own root, as from a proxy, with the outer path in a header; a folder's redirect,
        // which the library sends, goes to that path, and no '..' climbs into it
        var text = await GetStringAsync(host, "/apps//Echo.aspx?x=1");
        Assert.Equal("/Echo.aspx", Lines.Get(text, "path"));
        Assert.Equal("/Echo.aspx?x=1", Lines.Get(text, "rawUrl"));
        Assert.Equal("/apps", Lines.Get(text, "header[X-Forwarded-Prefix]"));
        var redirect = await RawHttp.SendAsync(host.Address, "HEAD", "/apps//folder?x=1");
        Assert.Equal(301, redirect.Status);
        Assert.Equal("/apps/folder/?x=1", redirect.Headers["Location"]);
        Assert.Equal(400, (await RawHttp.GetAsync(host.Address, "/apps/..%5Cwhich.txt")).Status);

        // the path as Kestrel decoded it
        Assert.Equal(new[] { "/apps //which.txt", "/apps /x/..\\which.txt", "/apps /%2Fwhich.txt", "/apps //Echo.aspx", "/apps //folder", "/apps /..\\which.txt" }, after);
    }

    [Fact]
    public async Task PathBaseBesideTheApplicationsOwnRootGoesToItInAHeader()
    {
        await using var host = await SiteHost.StartAsync((app, site) => app.UsePathBase("/portal").MapSystemWeb("/legacy", site, OnFirstRequest));

        // which the second request has none of
        foreach (var (target, prefix) in new[] { ("/portal/legacy/Echo.aspx?x=1", "/portal/legacy"), ("/legacy/Echo.aspx?x=1", null) })
        {
            var text = await GetStringAsync(host, target);

            Assert.Equal("/legacy/Echo.aspx", Lines.Get(text, "path"));
            Assert.Equal("/legacy/Echo.aspx?x=1", Lines.Get(text, "rawUrl"));
            Assert.Equal(prefix, Lines.Get(text, "header[X-Forwarded-Prefix]"));
        }
    }

    [Fact]
    public async Task RawUrlIsTheOneSentWhereMiddlewareRewroteThePath()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use((context, next) =>
            {
                context.Request.Path = "/Echo.aspx/extra";
                context.Request.QueryString = new QueryString("?id=1");

                // as from a server that keeps none
                if (context.Request.Headers.ContainsKey("No-Target"))
                    context.Features.Get<IHttpRequestFeature>()!.RawTarget = "";

                return next();
            });
            app.MapSystemWeb("/", site, OnFirstRequest);
        });

        // its path is made canonical, and is otherwise as sent; the last names the site's own host, as HTTP/1.1 allows
        foreach (var target in new[] { "/products/%201?a=1", "//products%5C%201?a=1", "/x/../products//%201?a=1", host.Address + "products%2F%201?a=1" })
        {
            var text = await GetStringAsync(host, target);

            Assert.Equal("/Echo.aspx/extra", Lines.Get(text, "path"));
            Assert.Equal("1", Lines.Get(text, "query[id]"));
            Assert.Equal("/products/%201?a=1", Lines.Get(text, "rawUrl"));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, "/products/1") { Headers = { { "No-Target", "1" } } };
        var untargeted = await (await host.Client.SendAsync(request)).Content.ReadAsStringAsync();
        Assert.Equal("/Echo.aspx/extra?id=1", Lines.Get(untargeted, "rawUrl"));
    }

    /// <summary>
    /// A folder's <c>web.config</c> that lets any character into a path, where ASP.NET refuses a percent sign by default.
    /// </summary>
    const string AllowEveryCharacter = @"<?xml version=""1.0"" encoding=""utf-8""?>
<configuration>
    <system.web>
        <httpRuntime requestPathInvalidCharacters="""" />
    </system.web>
</configuration>
";

    [Fact]
    public async Task EscapedSlashBesideAPercentSignStaysInThePathAndInTheRawUrl()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            Directory.CreateDirectory(Path.Combine(site, "percent"));
            File.Copy(Path.Combine(site, "Echo.aspx"), Path.Combine(site, "percent", "Echo.aspx"));
            File.WriteAllText(Path.Combine(site, "percent", "web.config"), AllowEveryCharacter);
            app.MapSystemWeb("/", site, OnFirstRequest);
        });

        // Kestrel makes a %2F of %252F too, so none is taken for a slash. Were it one in the raw URL alone, that of the
        // fourth would name another page than the one that runs. In a whole URL, the last, Kestrel decodes each %2F itself
        foreach (var (target, path, rawUrl) in new[]
        {
            ("/percent/Echo.aspx/50%25", "/percent/Echo.aspx/50%", "/percent/Echo.aspx/50%25"),
            ("/percent/Echo.aspx/a%5Cb%25", "/percent/Echo.aspx/a/b%", "/percent/Echo.aspx/a/b%25"),
            ("/percent/Echo.aspx/a%2Fb%252Fc", "/percent/Echo.aspx/a%2Fb%2Fc", "/percent/Echo.aspx/a%2Fb%252Fc"),
            ("/percent/Echo.aspx/%25%2F..%2F..%2F..%2FEcho.aspx", "/percent/Echo.aspx/%%2F..%2F..%2F..%2FEcho.aspx", "/percent/Echo.aspx/%25%2F..%2F..%2F..%2FEcho.aspx"),
            (host.Address + "percent/Echo.aspx/a%2Fb%252Fc", "/percent/Echo.aspx/a/b%2Fc", "/percent/Echo.aspx/a/b%252Fc"),
        })
        {
            var text = await GetStringAsync(host, target);

            Assert.Equal(path, Lines.Get(text, "path"));
            Assert.Equal(rawUrl, Lines.Get(text, "rawUrl"));
        }
    }

#if !NET
    [Fact]
    public async Task IntegratedApplicationServesPathThatIsNotCanonicalInPlaceToo()
    {
        var site = SiteHost.CopySite();
        try
        {
            await using var process = await IntegratedSiteProcess.StartAsync(site);
            var address = process.Client.BaseAddress!;

            foreach (var target in new[] { "//folder/index.html", "/folder%5Cindex.html", "/x%2F..%5Cfolder//" })
            {
                var file = await RawHttp.GetAsync(address, target);
                Assert.Equal(200, file.Status);
                Assert.Contains("folder-index-marker", Encoding.UTF8.GetString(file.Body));
            }

            var page = await RawHttp.SendAsync(address, "POST", "/folder%5C..%5CEcho.aspx//extra?a=1", "alpha=1");
            var text = Encoding.UTF8.GetString(page.Body);
            Assert.Equal(200, page.Status);
            Assert.Equal("POST", Lines.Get(text, "method"));
            Assert.Equal("/Echo.aspx/extra", Lines.Get(text, "path"));
            Assert.Equal("/Echo.aspx", Lines.Get(text, "filePath"));
            Assert.Equal("/extra", Lines.Get(text, "pathInfo"));
            Assert.Equal("/Echo.aspx/extra?a=1", Lines.Get(text, "rawUrl"));
            Assert.Equal("alpha=1", Lines.Get(text, "body"));

            Assert.Equal(404, (await RawHttp.GetAsync(address, "/folder%5C..%5Cbin/secret.txt")).Status);
            Assert.Equal(400, (await RawHttp.GetAsync(address, "/..%5Cfolder/")).Status);

            var redirect = await RawHttp.GetAsync(address, "//folder?x=1");
            Assert.Equal(301, redirect.Status);
            Assert.Equal("/folder/?x=1", redirect.Headers["Location"]);
        }
        finally
        {
            SiteHost.Delete(site);
        }
    }

#endif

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
        foreach (var target in new[] { "/admin%5Cusers.txt", "//admin/users.txt", "/x/..%5Cadmin/users.txt", "/admin%2Fusers.txt" })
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
