using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// An application that needs an AppDomain while its last is still registered under its app ID: one a host before it
/// left, on the same folder and path, which ASP.NET keeps in its table while it waits out a change to the site
/// (httpRuntime's <c>waitChangeNotification</c>). A new object created under the app ID would land in that AppDomain.
/// How long a request waits is among the <see cref="StillRegisteredTimeoutTests"/>.
/// </summary>
public sealed class StillRegisteredTests
{

    /// <summary>
    /// A page that says whether ASP.NET has begun to shut the AppDomain down, not only decided to: it has then taken the
    /// time of the change, which it waits out from. A shutdown started before that, a stopping host's, would not wait.
    /// </summary>
    const string InitiatedPage = @"<%@ Page Language=""C#"" ContentType=""text/plain"" EnableViewState=""false"" EnableSessionState=""false"" %><%
    Response.Write(""shutdownInitiated: "" + typeof(System.Web.Hosting.HostingEnvironment).GetProperty(""ShutdownInitiated"", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null, null) + ""\n"");
%>
";

    [Fact]
    public async Task ApplicationWaitsForItsLastAppDomainToLeaveAspNetsTable()
    {
        var site = SiteHost.CopySite();
        try
        {
            SiteHost.WaitOutChanges(site, 6);
            var before = await LeaveRegisteredAsync(site);

            // the next host takes the same app ID and, starting, waits for that AppDomain to leave ASP.NET's table
            await using var host = await SiteHost.StartAsync((app, _) => app.MapSystemWeb("/", site));
            var after = await host.Client.GetStringAsync("/Echo.aspx");

            Assert.NotEqual(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
            Assert.Equal(Lines.Get(before, "appId"), Lines.Get(after, "appId"));
            Assert.Equal(Lines.Get(before, "codegenDir"), Lines.Get(after, "codegenDir"));
            Assert.Equal("edited", Lines.Get(after, "greeting"));
            Assert.Contains(host.Log.Entries, entry => entry.StartsWith("Information", StringComparison.Ordinal) && entry.Contains("is still registered under app ID"));
            Assert.DoesNotContain(host.Log.Entries, entry => entry.Contains("requests get 503"));
        }
        finally
        {
            SiteHost.Delete(site);
        }
    }

    /// <summary>
    /// Serves <paramref name="site"/> in a host, edits its <c>web.config</c>, waits for ASP.NET to begin to unload the
    /// AppDomain, and stops the host, which waits no longer for that AppDomain to go than ASP.NET takes to begin: ASP.NET
    /// keeps it in its table while it waits out the change, and the host gives back the app ID. Returns what
    /// <c>Echo.aspx</c> said before the edit; <paramref name="sinceChange"/>, if given, is started at the edit.
    /// </summary>
    internal static async Task<string> LeaveRegisteredAsync(string site, Stopwatch? sinceChange = null)
    {
        File.WriteAllText(Path.Combine(site, "Initiated.aspx"), InitiatedPage);

        await using var host = await SiteHost.StartAsync((app, _) => app.MapSystemWeb("/", site, options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(500)));
        var before = await host.Client.GetStringAsync("/Echo.aspx");
        Assert.Equal("False", Lines.Get(await host.Client.GetStringAsync("/Initiated.aspx"), "shutdownInitiated"));

        var file = Path.Combine(site, "web.config");
        File.WriteAllText(file, File.ReadAllText(file).Replace("hello from web.config", "edited"));
        sinceChange?.Start();

        // the AppDomain serves while ASP.NET waits out the change
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var response = await host.Client.GetAsync("/Initiated.aspx");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            if (Lines.Get(await response.Content.ReadAsStringAsync(), "shutdownInitiated") == "True")
                return before;

            if (stopwatch.Elapsed > TimeSpan.FromSeconds(10))
                Assert.Fail("ASP.NET did not begin to unload the AppDomain within 10 seconds.");

            await Task.Delay(50);
        }
    }

}
