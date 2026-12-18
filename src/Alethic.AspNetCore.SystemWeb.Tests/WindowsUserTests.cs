using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.AccessControl;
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
    /// Serves the test site to users that say who they are in a header.
    /// </summary>
    /// <param name="config">What to put into the <c>system.web</c> of its <c>web.config</c>.</param>
    /// <param name="open">Whether the other account may read the site. A change to that while the application runs would recycle
    /// it, and the next AppDomain could not even load ASP.NET's assemblies if its first request impersonates that account.</param>
    /// <param name="leave">Whether the host lets go of the account once the application has the request, and before it asks who
    /// sent it, as <c>User.ashx</c> does with <c>wait=1</c>.</param>
    static Task<SiteHost> StartAsync(string config = "", bool open = false, bool leave = false) => SiteHost.StartAsync((app, site) =>
    {
        if (open)
            OpenToOther(site);

        const string Section = "<system.web>";
        var file = Path.Combine(site, "web.config");
        var text = File.ReadAllText(file);
        Assert.Contains(Section, text);
        File.WriteAllText(file, text.Replace(Section, Section + config));

        app.Use((context, next) => SignInAsync(context, next, leave ? Path.Combine(site, "App_Data", "waiting") : null));
        app.MapSystemWeb("/", site);
    });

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

        using var identity = user == "own" ? WindowsAccounts.CreateOwn(context.Request.Headers["X-Type"]!) : WindowsAccounts.CreateOther(context.Request.Headers["X-Type"]!);
        context.User = new WindowsPrincipal(identity);
        var response = next();
        if (waiting != null)
        {
            while (!File.Exists(waiting) && !response.IsCompleted)
                await Task.Delay(20);

            identity.Dispose();
        }

        await response;
    }

    static async Task<string> GetAsync(SiteHost host, string path, string? user, string type = "Negotiate", string method = "GET", HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (user != null)
        {
            request.Headers.Add("X-User", user);
            request.Headers.Add("X-Type", type);
        }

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
        host.Log.Expect(" to /Download.ashx is not whole, as part of it could not be sent: System.UnauthorizedAccessException");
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

    [Theory]
    [InlineData("own")]
    [InlineData("other")]
    public async Task ApplicationKeepsTheAccountAsLongAsItHasTheRequest(string user)
    {
        await using var host = await StartAsync(open: true, leave: true);
        await GetAsync(host, "/User.ashx", user: null);

        // the host has let go of the account when the handler asks for it
        var response = GetAsync(host, "/User.ashx?wait=1", user);
        await Task.Delay(1000);
        Assert.False(response.IsCompleted);
        File.WriteAllText(Path.Combine(host.SitePath, "App_Data", "go"), "");
        var name = user == "own" ? WindowsAccounts.OwnName : WindowsAccounts.OtherName;
        Assert.Equal(name, Lines.Get(await response, "logonUser"));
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
