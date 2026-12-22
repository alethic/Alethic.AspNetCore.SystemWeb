using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Whom an application takes a request to come from: the Windows account that the host has signed in, or nobody.
/// </summary>
public sealed class WindowsUserTests
{

    /// <summary>
    /// Serves the test site to users that say who they are in a header, and how the host is to have them: see
    /// <see cref="How"/>.
    /// </summary>
    /// <param name="config">What to put into the <c>system.web</c> of its <c>web.config</c>.</param>
    /// <param name="open">Whether the other account may read the site. A change to that while the application runs would recycle
    /// it, and the next AppDomain could not even load ASP.NET's assemblies if its first request impersonates that account.</param>
    /// <param name="leave">Whether the host lets go of the account once the application has the request, and before it asks who
    /// sent it, as <c>User.ashx</c> does with <c>wait=1</c>.</param>
    /// <param name="startLate">Whether the application starts only with the first request, which then waits for it.</param>
    static Task<SiteHost> StartAsync(string config = "", bool open = false, bool leave = false, bool startLate = false) => SiteHost.StartAsync((app, site) =>
    {
        if (open)
            OpenToOther(site);

        const string Section = "<system.web>";
        var file = Path.Combine(site, "web.config");
        var text = File.ReadAllText(file);
        Assert.Contains(Section, text);
        File.WriteAllText(file, text.Replace(Section, Section + config));

        app.Use(ImpersonateAsync);
        app.Use((context, next) => SignInAsync(context, next, leave ? Path.Combine(site, "App_Data", "waiting") : null));
        app.MapSystemWeb("/", site, options => options.StartImmediately = !startLate);
    });

    /// <summary>
    /// How the host is to have a request's user, beside the usual.
    /// </summary>
    enum How
    {
        /// <summary>
        /// The user the host signed in, alone.
        /// </summary>
        Usual,

        /// <summary>
        /// The account among other identities: after one that another scheme signed in, and after one of Windows' that didn't
        /// sign in, as HTTP.sys has for a request nobody signed in with.
        /// </summary>
        Among,

        /// <summary>
        /// The host lets go of the account as soon as it has handed the request on, as middleware does that disposes it without
        /// waiting for the rest of the pipeline.
        /// </summary>
        LettingGoEarly,

        /// <summary>
        /// The host's middleware impersonates the other account for the request.
        /// </summary>
        AsOther,
    }

    static How HowOf(HttpContext context) => Enum.TryParse<How>(context.Request.Headers["X-How"], out var how) ? how : How.Usual;

    /// <summary>
    /// Whether the token of an account that the host let go of early was closed once the request had ended, as it is once
    /// nothing holds on to it any more.
    /// </summary>
    static readonly TaskCompletionSource<bool> closedOnceEnded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    static async Task ImpersonateAsync(HttpContext context, Func<Task> next)
    {
        if (HowOf(context) != How.AsOther)
        {
            await next();
            return;
        }

        using var other = WindowsAccounts.CreateOther("Negotiate");
#if NET
        await WindowsIdentity.RunImpersonatedAsync(other.AccessToken, next);
#else
        using (other.Impersonate())
            await next();
#endif
    }

    /// <param name="context">The request, whose headers say who signed in, and how.</param>
    /// <param name="next">The rest of the pipeline.</param>
    /// <param name="waiting">The file that says that the application has the request, once the host is to let go of the account;
    /// <c>null</c> for it to keep that until the request has ended.</param>
    static async Task SignInAsync(HttpContext context, Func<Task> next, string? waiting)
    {
        string? user = context.Request.Headers["X-User"];
        if (user == null)
        {
            await next();
            return;
        }

        var how = HowOf(context);
        using var identity = user == "own" ? WindowsAccounts.CreateOwn(context.Request.Headers["X-Type"]!) : WindowsAccounts.CreateOther(context.Request.Headers["X-Type"]!);
        using var anonymous = how == How.Among ? WindowsIdentity.GetAnonymous() : null;
        context.User = anonymous == null
            ? new WindowsPrincipal(identity)
            : new ClaimsPrincipal(new ClaimsIdentity[] { new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "somebody") }, "Cookies"), anonymous, identity });
        var token = identity.AccessToken;
        var response = next();
        if (how == How.LettingGoEarly)
            identity.Dispose();

        if (waiting != null)
        {
            while (!File.Exists(waiting) && !response.IsCompleted)
                await Task.Delay(20);

            identity.Dispose();
        }

        await response;
        if (how == How.LettingGoEarly)
            closedOnceEnded.TrySetResult(token.IsClosed);
    }

    static async Task<string> GetAsync(SiteHost host, string path, string? user, string type = "Negotiate", string method = "GET", HttpStatusCode expected = HttpStatusCode.OK, How how = How.Usual)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (user != null)
        {
            request.Headers.Add("X-User", user);
            request.Headers.Add("X-Type", type);
        }
        if (how != How.Usual)
            request.Headers.Add("X-How", how.ToString());

        using var response = await host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode} for {(int)expected}: {text}");
        return text;
    }

    [Theory]
    [InlineData("Negotiate", "Negotiate")]
    [InlineData("NTLM", "NTLM")]

    // which no client asks for by that name
    [InlineData("Kerberos", "Negotiate")]
    public async Task SignedInAccountIsTheApplicationsUser(string type, string expected)
    {
        await using var host = await StartAsync();

        var text = await GetAsync(host, "/User.ashx", "own", type);
        foreach (var name in new[] { "LOGON_USER", "AUTH_USER", "REMOTE_USER", "user", "logonUser" })
            Assert.Equal((name, WindowsAccounts.OwnName), (name, Lines.Get(text, name)));
        foreach (var name in new[] { "AUTH_TYPE", "userType", "logonUserType" })
            Assert.Equal((name, expected), (name, Lines.Get(text, name)));
        Assert.Equal("True", Lines.Get(text, "userIsAuthenticated"));
        Assert.Equal("True", Lines.Get(text, "logonUserIsAuthenticated"));

        // the test's own account comes with a primary token, which no thread can impersonate: the application has one that
        // can, and that acts as the account on other computers too, where Windows lets it
        Assert.Equal("Delegation", Lines.Get(text, "logonUserLevel"));
    }

    /// <summary>
    /// The first Windows identity that signed in is the account, as <see cref="How.Among"/> has it: as a host's policy that
    /// names more than one scheme leaves the user.
    /// </summary>
    [Fact]
    public async Task SignedInAccountIsFoundAmongOtherIdentities()
    {
        await using var host = await StartAsync();

        var text = await GetAsync(host, "/User.ashx", "own", how: How.Among);
        foreach (var name in new[] { "LOGON_USER", "AUTH_USER", "user", "logonUser" })
            Assert.Equal((name, WindowsAccounts.OwnName), (name, Lines.Get(text, name)));
        Assert.Equal("Negotiate", Lines.Get(text, "AUTH_TYPE"));
    }

    [Fact]
    public async Task NobodyIsTheApplicationsUserUnlessSignedIn()
    {
        await using var host = await StartAsync();

        // as under IIS, which says it is the application pool's account that asks, though nobody signed in with it
        var text = await GetAsync(host, "/User.ashx", user: null);
        foreach (var name in new[] { "LOGON_USER", "AUTH_USER", "REMOTE_USER", "AUTH_TYPE", "user", "userType", "logonUserType" })
            Assert.Equal((name, ""), (name, Lines.Get(text, name)));
        Assert.Equal("False", Lines.Get(text, "userIsAuthenticated"));
        Assert.Equal("False", Lines.Get(text, "logonUserIsAuthenticated"));
        Assert.Equal(WindowsAccounts.OwnName, Lines.Get(text, "logonUser"));
        Assert.Equal(WindowsAccounts.OwnName, Lines.Get(text, "thread"));
    }

    /// <summary>
    /// The account of a request nobody signed in with is the host process's, though the first such request comes while the
    /// host's middleware impersonates another. The first request of all, signed in, has the page compiled as the host.
    /// </summary>
    [Fact]
    public async Task NobodyIsTheHostProcessEvenIfFirstImpersonatingAnother()
    {
        await using var host = await StartAsync(open: true);

        Assert.Equal("pong", await GetAsync(host, "/Ping.ashx", "own"));
        Assert.Equal("pong", await GetAsync(host, "/Ping.ashx", user: null, how: How.AsOther));
        Assert.Equal(WindowsAccounts.OwnName, Lines.Get(await GetAsync(host, "/User.ashx", user: null), "logonUser"));
    }

    /// <summary>
    /// A host that lets go of the account as soon as it has handed the request on, here while the application has yet to start:
    /// the account's token crosses to ASP.NET as a handle, which the library holds on to until ASP.NET has one of its own, and
    /// no longer.
    /// </summary>
    [Fact]
    public async Task AccountHandedOnIsKeptUntilAspNetHasIt()
    {
        await using var host = await StartAsync(startLate: true);

        // signed in, and not nobody, whom ASP.NET would also have as the host's own account
        var text = await GetAsync(host, "/User.ashx", "own", how: How.LettingGoEarly);
        Assert.Equal(WindowsAccounts.OwnName, Lines.Get(text, "LOGON_USER"));
        Assert.Equal(WindowsAccounts.OwnName, Lines.Get(text, "logonUser"));
        Assert.Equal("True", Lines.Get(text, "logonUserIsAuthenticated"));

        // the host's middleware tells once the request has ended
        Assert.Same(closedOnceEnded.Task, await Task.WhenAny(closedOnceEnded.Task, Task.Delay(TimeSpan.FromSeconds(60))));
        Assert.True(await closedOnceEnded.Task);
    }

    [Fact]
    public async Task ApplicationThatTurnsNobodyAwayUnlessSignedIn()
    {
        await using var host = await StartAsync("<authorization><deny users=\"?\" /></authorization>");

        await GetAsync(host, "/User.ashx", user: null, expected: HttpStatusCode.Unauthorized);
        await GetAsync(host, "/User.ashx", "own");
    }

    [Fact]
    public async Task ApplicationThatImpersonatesRunsAsTheSignedInAccount()
    {
        await using var host = await StartAsync("<identity impersonate=\"true\" />", open: true);

        // the first of them, as nobody, compiles it
        Assert.Equal(WindowsAccounts.OwnName, Lines.Get(await GetAsync(host, "/User.ashx", user: null), "thread"));
        Assert.Equal(WindowsAccounts.OtherName, Lines.Get(await GetAsync(host, "/User.ashx", "other"), "thread"));
        Assert.Equal(WindowsAccounts.OwnName, Lines.Get(await GetAsync(host, "/User.ashx", "own"), "thread"));
        Assert.Equal(WindowsAccounts.OwnName, Lines.Get(await GetAsync(host, "/User.ashx", user: null), "thread"));
    }

    [Fact]
    public async Task ApplicationThatDoesNotImpersonateRunsAsTheHost()
    {
        await using var host = await StartAsync(open: true);

        var text = await GetAsync(host, "/User.ashx", "other");
        Assert.Equal(WindowsAccounts.OtherName, Lines.Get(text, "user"));
        Assert.Equal(WindowsAccounts.OwnName, Lines.Get(text, "thread"));
    }

    [Fact]
    public async Task FileIsOnlyForAccountsThatMayReadIt()
    {
        await using var host = await StartAsync();

        Assert.Contains("Access is denied", await GetAsync(host, "/User.ashx", "other", expected: HttpStatusCode.Unauthorized));
        Assert.Contains("Access is denied", await GetAsync(host, "/static.html", "other", expected: HttpStatusCode.Unauthorized));

        File.Copy(Path.Combine(host.SitePath, "static.html"), Path.Combine(host.SitePath, "open.html"));
        OpenToOther(Path.Combine(host.SitePath, "open.html"));
        Assert.Equal(await GetAsync(host, "/static.html", "own"), await GetAsync(host, "/open.html", "other"));
    }

    /// <summary>
    /// ASP.NET's side opens a file as it goes out, as the account its thread impersonates just then. The host, which may read it
    /// in any case, has only what that could open.
    /// </summary>
    [Fact]
    public async Task FileGoesOutOnlyIfTheImpersonatedAccountMayReadIt()
    {
        await using var host = await StartAsync(open: true);
        host.Log.Expect(" to /Download.ashx is not whole, as part of it could not be sent. System.UnauthorizedAccessException");
        var content = new string('x', 200000);
        var file = new FileInfo(Path.Combine(host.SitePath, "App_Data", "file.txt"));
        File.WriteAllText(file.FullName, content);
        using var own = WindowsIdentity.GetCurrent();
        var access = new FileSecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new FileSystemAccessRule(own.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        file.SetAccessControl(access);

        const string Url = "/Download.ashx?how=transmit&file=file.txt&then=impersonate";
        Assert.Equal("before" + content + "after", await GetAsync(host, Url, "own"));
        Assert.Equal("", await GetAsync(host, Url, "other", expected: HttpStatusCode.InternalServerError));
    }

    /// <summary>
    /// What IIS does too: ASP.NET has it that whoever sends another method than <c>GET</c>, <c>POST</c> or <c>HEAD</c> wants
    /// to write to the file, which with nobody signed in is the server's account.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OtherMethodsAreOnlyForAccountsThatMayWriteToTheFile(bool checks)
    {
        await using var host = await StartAsync(checks ? "" : "<httpModules><remove name=\"FileAuthorization\" /></httpModules>");
        Assert.Equal("PUT", Lines.Get(await GetAsync(host, "/User.ashx", user: null, method: "PUT"), "method"));

        var file = new FileInfo(Path.Combine(host.SitePath, "ReadOnly.ashx"));
        File.Copy(Path.Combine(host.SitePath, "User.ashx"), file.FullName);
        using var own = WindowsIdentity.GetCurrent();
        var access = file.GetAccessControl();
        access.AddAccessRule(new FileSystemAccessRule(own.User!, FileSystemRights.WriteData, AccessControlType.Deny));
        file.SetAccessControl(access);

        Assert.Equal("GET", Lines.Get(await GetAsync(host, "/ReadOnly.ashx", user: null), "method"));
        await GetAsync(host, "/ReadOnly.ashx", user: null, method: "PUT", expected: checks ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
    }

    /// <summary>
    /// The host lets go of the account once the application has the request, and before the handler asks who sent it. In
    /// <c>Windows</c> mode, Windows authentication has asked by then; under forms authentication, nothing has.
    /// </summary>
    [Theory]
    [InlineData("own", "Windows")]
    [InlineData("other", "Windows")]
    [InlineData("other", "Forms")]
    public async Task ApplicationKeepsTheAccountAsLongAsItHasTheRequest(string user, string mode)
    {
        await using var host = await StartAsync($"<authentication mode=\"{mode}\" />", open: true, leave: true);
        await GetAsync(host, "/User.ashx", user: null);

        // the host has let go of the account when the handler asks for it
        var response = GetAsync(host, "/User.ashx?wait=1", user);
        await Task.Delay(1000);
        Assert.False(response.IsCompleted);
        File.WriteAllText(Path.Combine(host.SitePath, "App_Data", "go"), "");
        var name = user == "own" ? WindowsAccounts.OwnName : WindowsAccounts.OtherName;
        var text = await response;
        Assert.Equal(name, Lines.Get(text, "logonUser"));
        Assert.Equal(name, Lines.Get(text, "LOGON_USER"));
    }

    /// <summary>
    /// Lets the other account read a file, or a folder and all that is in it.
    /// </summary>
    static void OpenToOther(string path)
    {
        var other = new SecurityIdentifier(WellKnownSidType.AnonymousSid, null);
        if (File.Exists(path))
        {
            var file = new FileInfo(path);
            var access = file.GetAccessControl();
            access.AddAccessRule(new FileSystemAccessRule(other, FileSystemRights.Read, AccessControlType.Allow));
            file.SetAccessControl(access);
        }
        else
        {
            var folder = new DirectoryInfo(path);
            var access = folder.GetAccessControl();
            access.AddAccessRule(new FileSystemAccessRule(other, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            folder.SetAccessControl(access);
        }
    }

}
