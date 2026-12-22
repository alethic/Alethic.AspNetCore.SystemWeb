using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

using AuthenticationSchemes = Microsoft.AspNetCore.Server.HttpSys.AuthenticationSchemes;

#if NET
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.Extensions.DependencyInjection;
#endif

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Windows users that sign in over HTTP, with the host set up as the README has it: on Kestrel by ASP.NET Core's Negotiate
/// authentication, which is .NET 10's only, and on HTTP.sys on both targets.
/// </summary>
public sealed class SignInTests
{

#if NET

    [Fact]
    public async Task KestrelSignsInEveryone()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapSystemWeb("/", site);
        }, addServices: services =>
        {
            services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
            services.AddAuthorization(options => options.FallbackPolicy = options.DefaultPolicy);
        });

        await AssertRefusedAsync(host, "");
        await AssertSignsInAsync(host, scheme: false);
    }

    [Fact]
    public async Task KestrelSignsInWhomTheApplicationAsksTo()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            AskToSignIn(site);
            app.UseAuthentication();
            app.Use((context, next) =>
            {
                context.Response.OnStarting(() => context.Response.StatusCode == 401 ? context.ChallengeAsync() : Task.CompletedTask);
                return next();
            });
            app.MapSystemWeb("/", site);
        }, addServices: services => services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate());

        await AssertOpenAsync(host);
        await AssertRefusedAsync(host, "Access is denied");
        await AssertSignsInAsync(host, scheme: false);
    }

#endif

    [Fact]
    public async Task HttpSysSignsInEveryone()
    {
        await using var host = await SiteHost.StartAsync((app, site) => app.MapSystemWeb("/", site), httpSys: options =>
        {
            options.Authentication.Schemes = AuthenticationSchemes.Negotiate | AuthenticationSchemes.NTLM;
            options.Authentication.AllowAnonymous = false;
        });

        await AssertRefusedAsync(host, "");
        await AssertSignsInAsync(host, scheme: true);
    }

    [Fact]
    public async Task HttpSysSignsInWhomTheApplicationAsksTo()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            AskToSignIn(site);
            app.MapSystemWeb("/", site);
        }, httpSys: options => options.Authentication.Schemes = AuthenticationSchemes.Negotiate | AuthenticationSchemes.NTLM);

        await AssertOpenAsync(host);
        await AssertRefusedAsync(host, "Access is denied");
        await AssertSignsInAsync(host, scheme: true);
    }

    /// <summary>
    /// Has the application itself turn away whoever asks for User.ashx without having signed in.
    /// </summary>
    static void AskToSignIn(string site)
    {
        var config = Path.Combine(site, "web.config");
        File.WriteAllText(config, File.ReadAllText(config).Replace("</configuration>", """
                <location path="User.ashx">
                    <system.web>
                        <authorization>
                            <deny users="?" />
                        </authorization>
                    </system.web>
                </location>
            </configuration>
            """));
    }

    /// <summary>
    /// Checks that a client that doesn't sign in gets what is open to everyone, and isn't asked to.
    /// </summary>
    static async Task AssertOpenAsync(SiteHost host)
    {
        using var response = await host.Client.GetAsync("/Echo.aspx");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(response.Headers.WwwAuthenticate);
    }

    /// <summary>
    /// Checks that it is asked to sign in for User.ashx, with an answer that has <paramref name="text"/> in it.
    /// </summary>
    static async Task AssertRefusedAsync(SiteHost host, string text)
    {
        using var response = await host.Client.GetAsync("/User.ashx");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(response.Headers.WwwAuthenticate, challenge => challenge.ToString() == "Negotiate");
        Assert.Contains(text, await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Signs in as a browser does where it takes the server to be of its own network: with the account it runs under, and with
    /// Negotiate, which it prefers to NTLM.
    /// </summary>
    /// <param name="host">The host to sign in to.</param>
    /// <param name="scheme">Whether <c>AUTH_TYPE</c> is the scheme the client signed in with, as under IIS, rather than what
    /// Negotiate settled on, which the computer's network decides.</param>
    static async Task AssertSignsInAsync(SiteHost host, bool scheme)
    {
        using var handler = new HttpClientHandler() { UseDefaultCredentials = true };
        using var client = new HttpClient(handler) { BaseAddress = host.Address, Timeout = TimeSpan.FromSeconds(60) };
        for (var i = 0; i < 2; i++)
        {
            var text = await client.GetStringAsync("/User.ashx");
            foreach (var name in new[] { "LOGON_USER", "AUTH_USER", "user", "logonUser" })
                Assert.Equal((name, WindowsAccounts.OwnName), (name, Lines.Get(text, name)));
            Assert.Equal("True", Lines.Get(text, "userIsAuthenticated"));
            Assert.Contains(Lines.Get(text, "AUTH_TYPE"), scheme ? new[] { "Negotiate" } : new[] { "Negotiate", "NTLM" });
        }

        using var response = await client.PostAsync("/Echo.aspx", new StringContent(new string('x', 100_000)));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new string('x', 100_000), Lines.Get(await response.Content.ReadAsStringAsync(), "body"));
    }

}
