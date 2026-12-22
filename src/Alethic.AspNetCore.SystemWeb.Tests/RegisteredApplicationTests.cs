using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

#if NET
using Microsoft.AspNetCore.HttpOverrides;
#endif

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// An application registered with <c>AddSystemWebApplication</c> and mapped by its name: one, wherever it is mapped, that
/// gets its requests as from a proxy in front of it.
/// </summary>
public sealed class RegisteredApplicationTests
{

    /// <summary>
    /// What has an application's redirects follow <c>X-Forwarded-Prefix</c>: the README's
    /// <c>Application_PreSendRequestHeaders</c>.
    /// </summary>
    const string GlobalAsax = """
        <%@ Application Language="C#" %>
        <script runat="server">
            protected void Application_PreSendRequestHeaders(object sender, EventArgs e)
            {
                string prefix = Request.Headers["X-Forwarded-Prefix"];
                if (prefix == null || Response.RedirectLocation == null)
                    return;

                Uri location, root = new Uri(Request.Url, VirtualPathUtility.AppendTrailingSlash(Request.ApplicationPath));
                if (Uri.TryCreate(Request.Url, Response.RedirectLocation, out location) && root.IsBaseOf(location))
                    Response.RedirectLocation = VirtualPathUtility.AppendTrailingSlash(prefix) + root.MakeRelativeUri(location).OriginalString;
            }
        </script>
        """;

    const string LoginPage = """
        <%@ Page Language="C#" %>
        <script runat="server">
            void Page_Load() { if (Request.QueryString["user"] != null) FormsAuthentication.RedirectFromLoginPage(Request.QueryString["user"], false); }
        </script>
        """;

    const string MemberPage = """
        <%@ Page Language="C#" %>
        <html><body><form runat="server">
            <p>user: <%= User.Identity.Name %></p>
            <asp:HyperLink runat="server" NavigateUrl="~/Echo.aspx?from=control" Text="control" />
            <a href="<%= VirtualPathUtility.ToAbsolute("~/Echo.aspx", Request.Headers["X-Forwarded-Prefix"]) %>?from=code">code</a>
            <a href="../Echo.aspx?from=relative">relative</a>
        </form></body></html>
        """;

    /// <summary>
    /// A page in the output cache, which all the application's paths share.
    /// </summary>
    const string CachedPage = """<%@ Page Language="C#" %><%@ OutputCache Duration="600" VaryByParam="None" VaryByHeader="X-Forwarded-Prefix" %><%= VirtualPathUtility.ToAbsolute("~/Echo.aspx", Request.Headers["X-Forwarded-Prefix"]) %>""";

    const string Members = """
        <?xml version="1.0" encoding="utf-8"?>
        <configuration>
            <system.web>
                <authorization>
                    <deny users="?" />
                </authorization>
            </system.web>
        </configuration>
        """;

    /// <summary>
    /// A page that redirects to its own whole URL, or to the one it is asked for.
    /// </summary>
    const string GoPage = """<%@ Page Language="C#" %><% Response.Redirect(Request.QueryString["to"] ?? Request.Url.AbsoluteUri); %>""";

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

    static Task<HttpResponseMessage> GetAsync(HttpClient client, string url, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (name, value) in headers)
            Assert.True(request.Headers.TryAddWithoutValidation(name, value));

        return client.SendAsync(request);
    }

    static async Task<string> GetStringAsync(HttpClient client, string url, params (string Name, string Value)[] headers)
    {
        using var response = await GetAsync(client, url, headers);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task OneApplicationServesEveryPathItIsMappedAt()
    {
        await using var host = await SiteHost.StartAsync((app, _) =>
        {
            app.MapSystemWebApplication("/shop", "shop");
            app.MapWhen(context => context.Request.Headers.ContainsKey("Tenant"), branch => branch.MapSystemWebApplication("/tenants/blue", "shop"));

            // which is /
            app.MapSystemWebApplication("", "shop");
        }, register: (services, site) =>
        {
            // a service of the host's own under the application's name takes nothing from it
            services.AddKeyedSingleton("shop", "the host's own");
            services.AddSystemWebApplication("shop", "/shop", site);

            // one that nothing maps never starts, and so may lack even its folder
            services.AddSystemWebApplication("Shop", "/", Path.Combine(site, "missing"));
        });

        using var client = host.CreateClient(cookies: true);
        var answers = new[]
        {
            await GetStringAsync(client, "/shop/Session.aspx"),
            await GetStringAsync(client, "/tenants/blue/Session.aspx", ("Tenant", "blue")),
            await GetStringAsync(client, "/Session.aspx"),
        };

        // one session, in one AppDomain
        Assert.Equal(new[] { "1", "2", "3" }, answers.Select(a => Lines.Get(a, "count")));
        Assert.Single(answers.Select(a => Lines.Get(a, "session")).Distinct());
        Assert.Single(answers.Select(a => Lines.Get(a, "appDomain")).Distinct());
        Assert.Single(host.Log.Entries, entry => entry.Contains(" is ASP.NET application "));
    }

    [Fact]
    public async Task RequestComesAtTheApplicationsOwnRootWithTheBrowsersPathBesideIt()
    {
        await using var host = await SiteHost.StartAsync((app, _) =>
        {
            app.MapSystemWebApplication("/caf\u00e9", "caf\u00e9");
            app.MapSystemWebApplication("/apps/shop", "caf\u00e9");
            app.MapSystemWebApplication(new PathString("/50%25 off"), "root");
            app.Map("/outer", branch => branch.MapSystemWebApplication("/inner", "root"));
            app.MapSystemWebApplication("/", "caf\u00e9");
        }, register: (services, site) => services.AddSystemWebApplication("caf\u00e9", "/caf\u00e9", site).AddSystemWebApplication("root", "/", site));

        foreach (var (mapped, root, prefix) in new[]
        {
            ("/caf%C3%A9", "/caf\u00e9", "/caf%C3%A9"),
            ("/CAF%C3%89", "/caf\u00e9", "/CAF%C3%89"),
            ("/apps/shop", "/caf\u00e9", "/apps/shop"),
            ("/%61pps/shop", "/caf\u00e9", "/apps/shop"),
            ("", "/caf\u00e9", "/"),
            ("/50%2525%20off", "", "/50%2525%20off"),
            ("/outer/inner", "", "/outer/inner"),
        })
        {
            // sent as it is written here, where HttpClient would take out an escape it finds needless
            var response = await RawHttp.GetAsync(host.Address, mapped + "/Echo.aspx/a%20b?x=1");
            Assert.Equal(200, response.Status);
            var text = Encoding.UTF8.GetString(response.Body);

            Assert.Equal(root + "/Echo.aspx/a b", Lines.Get(text, "path"));
            Assert.Equal(root + "/Echo.aspx", Lines.Get(text, "filePath"));
            Assert.Equal("/a b", Lines.Get(text, "pathInfo"));
            Assert.Equal(root.Replace("\u00e9", "%C3%A9") + "/Echo.aspx/a%20b?x=1", Lines.Get(text, "rawUrl"));
            Assert.Equal($"{host.Address.GetLeftPart(UriPartial.Authority)}{root}/Echo.aspx/a b?x=1", Lines.Get(text, "url"));
            Assert.Equal(prefix, Lines.Get(text, "header[X-Forwarded-Prefix]"));

            // what the library sends the browser itself is for the browser's path
            foreach (var (target, location) in new[] { (mapped, prefix + "/?x=1"), (mapped + "/folder", (prefix == "/" ? "" : prefix) + "/folder/?x=1") }.Where(t => t.Item1 != ""))
            {
                var redirect = await RawHttp.GetAsync(host.Address, target + "?x=1");
                Assert.Equal(301, redirect.Status);
                Assert.Equal(location, redirect.Headers["Location"]);
            }
        }
    }

    [Fact]
    public async Task RedirectsOfTheApplicationGoOutAsItMadeThem()
    {
        await using var host = await SiteHost.StartAsync((app, _) => app.MapSystemWebApplication("/apps/shop", "shop"), register: (services, site) => services.AddSystemWebApplication("shop", "/shop", site));

        // to its own root, which ASP.NET fills in: an application that follows X-Forwarded-Prefix has put that there itself
        foreach (var (path, location) in new[]
        {
            ("/Redirect.aspx", "/shop/Echo.aspx?from=redirect"),
            ("/Echo.aspx?redirect=relative", "/shop/Other.aspx"),
            ("/Echo.aspx?redirect=raw", "/shop/Echo.aspx?redirect=raw"),
        })
            Assert.Equal(location, (await GetAsync(host.Client, "/apps/shop" + path)).Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task ForwardedHeadersAreTheHostsOwn()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.MapSystemWebApplication("/shop", "shop");
            app.MapSystemWebApplication("/apps/shop", "shop");
            app.MapSystemWeb("/", site);
        }, register: (services, site) => services.AddSystemWebApplication("shop", "/shop", site));

        // an application reads them by these names or, as many do, in the server variables, where a dash is an underscore
        var sent = new[]
        {
            ("X-Forwarded-For", "203.0.113.7"), ("X_Forwarded_For", "203.0.113.8"),
            ("X-Forwarded-Host", "other.example"), ("X_Forwarded_Host", "other.example"),
            ("x-forwarded-proto", "ftp"), ("X_Forwarded_Proto", "ftp"),
            ("X-Forwarded-Prefix", "/other"), ("X_Forwarded_Prefix", "/other"),
        };
        foreach (var path in new[] { "/shop", "/apps/shop" })
        {
            var variables = await GetStringAsync(host.Client, path + "/Variables.ashx", sent);
            Assert.Equal("127.0.0.1", Lines.Get(variables, "HTTP_X_FORWARDED_FOR"));
            Assert.Equal(host.Address.Authority, Lines.Get(variables, "HTTP_X_FORWARDED_HOST"));
            Assert.Equal("http", Lines.Get(variables, "HTTP_X_FORWARDED_PROTO"));
            Assert.Equal(path, Lines.Get(variables, "HTTP_X_FORWARDED_PREFIX"));
        }

        // one mapped with its folder, at its own root, gets what was sent, as under IIS
        var direct = await GetStringAsync(host.Client, "/Echo.aspx", sent.Where(h => h.Item1.Contains("-")).ToArray());
        Assert.Equal("203.0.113.7", Lines.Get(direct, "header[X-Forwarded-For]"));
        Assert.Equal("other.example", Lines.Get(direct, "header[X-Forwarded-Host]"));
        Assert.Equal("ftp", Lines.Get(direct, "header[x-forwarded-proto]"));
        Assert.Equal("/other", Lines.Get(direct, "header[X-Forwarded-Prefix]"));
        Assert.Null(Lines.Get(await GetStringAsync(host.Client, "/Echo.aspx"), "header[X-Forwarded-Prefix]"));
    }

    [Fact]
    public async Task ApplicationBehindAProxyIsToldWhatTheHostMadeOfItsHeaders()
    {
        await using var host = await SiteHost.StartAsync((app, _) =>
        {
#if NET
            app.UseForwardedHeaders(new ForwardedHeadersOptions() { ForwardedHeaders = ForwardedHeaders.All });
#else
            // that of ASP.NET Core 2 knows no prefix, so a host has to see to it itself
            app.Use((context, next) =>
            {
                var request = context.Request;
                context.Connection.RemoteIpAddress = IPAddress.Parse(request.Headers["X-Forwarded-For"]);
                request.Host = new HostString(request.Headers["X-Forwarded-Host"]);
                request.Scheme = request.Headers["X-Forwarded-Proto"];
                request.PathBase = PathString.FromUriComponent(request.Headers["X-Forwarded-Prefix"].ToString());
                return next();
            });
#endif
            app.MapSystemWebApplication("/apps/shop", "shop");
            app.MapSystemWebApplication("/portal", "shop");
            app.MapSystemWebApplication("/whole", "whole");
            app.MapSystemWebApplication("/", "shop");
        }, register: (services, site) =>
        {
            Directory.CreateDirectory(Path.Combine(site, "portal"));
            File.Copy(Path.Combine(site, "Echo.aspx"), Path.Combine(site, "portal", "Echo.aspx"));

            // otherwise Request.Url has the port the host listens on, as under IIS
            Replace(site, "web.config", "</appSettings>", "<add key=\"aspnet:UseHostHeaderForRequestUrl\" value=\"true\" /></appSettings>");
            services.AddSystemWebApplication("shop", "/shop", site).AddSystemWebApplication("whole", "/portal/whole", site);
        });

        // the proxy has taken its own prefix off the URL
        var sent = new[] { ("X-Forwarded-For", "203.0.113.7"), ("X-Forwarded-Host", "www.example.com"), ("X-Forwarded-Proto", "https"), ("X-Forwarded-Prefix", "/portal/") };
        foreach (var (path, page, prefix) in new[]
        {
            ("/apps/shop", "/Echo.aspx", "/portal/apps/shop"),
            ("", "/Echo.aspx", "/portal"),

            // a folder, a mapping and the proxy's prefix of the same name
            ("/portal", "/portal/Echo.aspx", "/portal/portal"),
        })
        {
            var text = await GetStringAsync(host.Client, path + page + "?x=1", sent);

            Assert.Equal($"/shop{page}?x=1", Lines.Get(text, "rawUrl"));
            Assert.Equal($"https://www.example.com/shop{page}?x=1", Lines.Get(text, "url"));
            Assert.Equal("203.0.113.7", Lines.Get(text, "userHostAddress"));
            Assert.Equal("203.0.113.7", Lines.Get(text, "header[X-Forwarded-For]"));
            Assert.Equal("www.example.com", Lines.Get(text, "header[X-Forwarded-Host]"));
            Assert.Equal("https", Lines.Get(text, "header[X-Forwarded-Proto]"));
            Assert.Equal(prefix, Lines.Get(text, "header[X-Forwarded-Prefix]"));
        }

        // where an application's root is the path browsers have it at, its redirects are right by themselves
        foreach (var (path, location) in new[] { ("/whole/Redirect.aspx", "/portal/whole/Echo.aspx?from=redirect"), ("/whole/folder", "/portal/whole/folder/") })
            Assert.Equal(location, (await GetAsync(host.Client, path, sent)).Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task PrefixIsCanonicalSoThatTheApplicationsURLsStayOnTheHost()
    {
        await using var host = await SiteHost.StartAsync((app, _) =>
        {
#if NET
            // which takes a prefix that starts with two slashes as it is
            app.UseForwardedHeaders(new ForwardedHeadersOptions() { ForwardedHeaders = ForwardedHeaders.All });
#else
            app.Use((context, next) =>
            {
                context.Request.PathBase = PathString.FromUriComponent(context.Request.Headers["X-Forwarded-Prefix"].ToString());
                return next();
            });
#endif
            app.MapSystemWebApplication("/apps/shop", "shop");
            app.MapSystemWebApplication("/", "shop");
        }, register: (services, site) =>
        {
            Write(site, "Global.asax", GlobalAsax);
            services.AddSystemWebApplication("shop", "/shop", site);
        });

        foreach (var (sent, path, prefix) in new[]
        {
            ("//attacker.example", "", "/attacker.example"),
            ("//attacker.example", "/apps/shop", "/attacker.example/apps/shop"),
            ("///attacker.example/", "", "/attacker.example"),
            ("/\\attacker.example", "", "/attacker.example"),
            ("/portal//./shop/", "", "/portal/shop"),
        })
        {
            var text = await GetStringAsync(host.Client, path + "/Echo.aspx", ("X-Forwarded-Prefix", sent));
            Assert.Equal(prefix, Lines.Get(text, "header[X-Forwarded-Prefix]"));

            // the redirects of an application that follows the prefix: to //attacker.example/Echo.aspx, if it were sent on
            // as it came
            using var redirect = await GetAsync(host.Client, path + "/Redirect.aspx", ("X-Forwarded-Prefix", sent));
            Assert.Equal(prefix + "/Echo.aspx?from=redirect", redirect.Headers.Location!.OriginalString);
        }

        // as a path that climbs above its root is
        using var above = await GetAsync(host.Client, "/Echo.aspx", ("X-Forwarded-Prefix", "/portal/../.."));
        Assert.Equal(HttpStatusCode.BadRequest, above.StatusCode);
    }

    [Fact]
    public async Task RawUrlIsTheOneSentAtTheOwnRootWhereMiddlewareRewroteThePath()
    {
        await using var host = await SiteHost.StartAsync((app, _) =>
        {
            app.Use((context, next) =>
            {
                context.Request.PathBase = context.Request.Headers["Prefix"].ToString();
                context.Request.Path = context.Request.Headers["Rewrite"].ToString();
                return next();
            });
            app.MapSystemWebApplication("/shop", "shop");
            app.MapSystemWebApplication("/apps/shop", "shop");
            app.MapSystemWebApplication("/", "shop");
        }, register: (services, site) => services.AddSystemWebApplication("shop", "/shop", site));

        foreach (var (sent, rewritten, rawUrl) in new[]
        {
            ("/apps/shop/products/5?x=1", "/apps/shop/Echo.aspx", "/shop/products/5?x=1"),
            ("/apps/shop?x=1", "/apps/shop/Echo.aspx", "/shop/?x=1"),
            ("/products/5?x=1", "/Echo.aspx", "/shop/products/5?x=1"),
            ("/shop/products/5?x=1", "/shop/Echo.aspx", "/shop/products/5?x=1"),

            // not the application's to begin with
            ("/old/5?x=1", "/shop/Echo.aspx", "/old/5?x=1"),
        })
        {
            // straight from the browser, and by way of a proxy that has taken its own prefix off
            foreach (var prefix in new[] { "", "/portal" })
            {
                var text = await GetStringAsync(host.Client, sent, ("Rewrite", rewritten), ("Prefix", prefix));

                Assert.Equal("/shop/Echo.aspx", Lines.Get(text, "path"));
                Assert.Equal(rawUrl, Lines.Get(text, "rawUrl"));
            }
        }
    }

    [Theory]
    [InlineData("/shop")]
    [InlineData("/")]
    public async Task ApplicationThatHeedsTheHeadersWorksAtEveryPath(string root)
    {
        await using var host = await SiteHost.StartAsync((app, _) =>
        {
            app.MapSystemWebApplication("/shop", "shop");
            app.MapSystemWebApplication("/tenants/blue", "shop");
            app.MapSystemWebApplication("/", "shop");
        }, register: (services, site) =>
        {
            Write(site, "Global.asax", GlobalAsax);
            Write(site, "Login.aspx", LoginPage);
            Write(site, "members/Default.aspx", MemberPage);
            Write(site, "members/web.config", Members);
            Write(site, "members/Cached.aspx", CachedPage);
            Write(site, "Go.aspx", GoPage);
            Replace(site, "web.config", "<customErrors mode=\"Off\" />", "<authentication mode=\"Forms\"><forms loginUrl=\"~/Login.aspx\" /></authentication><customErrors mode=\"On\" defaultRedirect=\"~/Error.aspx\" />");
            services.AddSystemWebApplication("shop", root, site);
        });

        foreach (var mapped in new[] { "/shop", "/tenants/blue", "" })
        {
            // in, by way of the login page
            using var client = host.CreateClient(cookies: true, redirects: true);
            using var login = await client.GetAsync(mapped + "/members/");
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var loginUrl = login.RequestMessage!.RequestUri!;
            Assert.Equal(mapped + "/Login.aspx", loginUrl.AbsolutePath, ignoreCase: true);

            using var members = await client.GetAsync(loginUrl + "&user=jane");
            Assert.Equal(HttpStatusCode.OK, members.StatusCode);
            var url = members.RequestMessage!.RequestUri!;
            Assert.Equal(mapped + "/members/", url.AbsolutePath);

            // where every URL it makes leads back to it
            var page = await members.Content.ReadAsStringAsync();
            Assert.Contains("user: jane", page);
            var links = Regex.Matches(page, "(href|action)=\"([^\"]*)\"").Cast<Match>().Select(m => new Uri(url, WebUtility.HtmlDecode(m.Groups[2].Value))).ToArray();
            Assert.Equal(new[] { "/members/", "/Echo.aspx?from=control", "/Echo.aspx?from=code", "/Echo.aspx?from=relative" }.Select(l => mapped + l), links.Select(l => l.PathAndQuery));
            foreach (var link in links)
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(link)).StatusCode);

            Assert.Equal(mapped + "/Echo.aspx", await client.GetStringAsync(mapped + "/members/Cached.aspx"));

            foreach (var (path, location) in new[]
            {
                // from the application's root, from the page, to its raw URL and to its whole one
                ("/Redirect.aspx", mapped + "/Echo.aspx?from=redirect"),
                ("/Echo.aspx?redirect=relative", mapped + "/Other.aspx"),
                ("/Echo.aspx?redirect=raw", mapped + "/Echo.aspx?redirect=raw"),
                ("/Go.aspx", mapped + "/Go.aspx"),

                // ASP.NET's own, for an error
                ("/missing.aspx", mapped + "/Error.aspx?aspxerrorpath=" + root.TrimEnd('/') + "/missing.aspx"),

                // and out of the application
                ("/Go.aspx?to=//sso.example.com/login", "//sso.example.com/login"),
                ("/Go.aspx?to=https://sso.example.com" + root, "https://sso.example.com" + root),
            })
                Assert.Equal(location, (await GetAsync(host.Client, mapped + path)).Headers.Location!.OriginalString);
        }
    }

    [Theory]
    [InlineData("Shop")]

    // from a setting that isn't there, say; the application mapped with its folder has no name either
    [InlineData(null)]
    public async Task NameThatIsNotRegisteredIsRefused(string? name)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var host = await SiteHost.StartAsync((app, site) =>
            {
                app.MapSystemWeb("/legacy", site, options => options.StartImmediately = false);
                app.MapSystemWebApplication("/shop", name!);
            }, register: (services, site) => services.AddSystemWebApplication("shop", "/shop", site));
        });

        Assert.Contains($"No classic ASP.NET application is registered as \"{name}\".", error.Message);
    }

    [Fact]
    public async Task MappingThatNoRequestCouldReachStartsNothing()
    {
        var log = new LogCapture();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var host = await SiteHost.StartAsync((app, site) =>
            {
                app.MapSystemWeb("/apps", site, options => options.StartImmediately = false);
                app.MapSystemWebApplication("/apps/shop", "shop");
            }, log: log, register: (services, site) => services.AddSystemWebApplication("shop", "/shop", site));
        });

        Assert.Contains("at /apps/shop:", error.Message);
        Assert.Single(log.Entries, entry => entry.Contains(" is ASP.NET application "));
    }

    [Fact]
    public void RegistrationIsRefusedForWhatCannotBeMapped()
    {
        var services = new ServiceCollection();
        services.AddSystemWebApplication("shop", "/shop", @"C:\sites\shop").AddSystemWebApplication("other", "/shop", @"C:\sites\shop");

        Assert.Equal("name", Assert.Throws<ArgumentException>(() => services.AddSystemWebApplication("shop", "/", @"C:\sites\other")).ParamName);
        Assert.Equal("name", Assert.Throws<ArgumentException>(() => services.AddSystemWebApplication("", "/", @"C:\sites\other")).ParamName);
        Assert.Equal("virtualPath", Assert.Throws<ArgumentException>(() => services.AddSystemWebApplication("third", "/third/", @"C:\sites\other")).ParamName);
    }

    [Fact]
    public void HostsOwnKeyedServicesMayHaveTheNameOfAnApplication()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton("shop", "the host's own");
        services.AddSystemWebApplication("shop", "/shop", @"C:\sites\shop");

        Assert.Single(services, s => s.IsKeyedService && s.ServiceType == typeof(SystemWebApplication) && Equals(s.ServiceKey, "shop"));
        using var provider = services.BuildServiceProvider();
        Assert.Equal("the host's own", provider.GetRequiredKeyedService<string>("shop"));
    }

}
