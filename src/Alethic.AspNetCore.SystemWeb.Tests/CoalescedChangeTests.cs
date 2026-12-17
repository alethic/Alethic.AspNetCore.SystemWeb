using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// A site whose web.config has ASP.NET wait out file changes (httpRuntime's <c>waitChangeNotification</c> and
/// <c>maxWaitChangeNotification</c>): ASP.NET decides to unload an AppDomain, and sets its <c>ShutdownReason</c>, that
/// long before it takes the AppDomain out of ApplicationManager's table and stops it. Under IIS the AppDomain serves
/// meanwhile, and so it does here. An AppDomain that ASP.NET decides to unload as it is created is among the
/// <see cref="CreationTests"/>.
/// </summary>
public sealed class CoalescedChangeTests
{

    [Fact]
    public async Task RequestsWhileAspNetWaitsOutAChangeAreServedByTheOldAppDomain()
    {
        // longer than the library waits for an AppDomain still registered, so a request held for the next would get 503
        await using var host = await SiteHost.StartAsync(configure: options => SiteHost.WaitOutChanges(options.PhysicalPath, 12));
        var before = await GetAsync(host);
        Assert.Equal("None", Lines.Get(before, "shutdownReason"));

        var file = Path.Combine(host.SitePath, "web.config");
        File.WriteAllText(file, File.ReadAllText(file).Replace("hello from web.config", "edited"));

        // ASP.NET has decided to unload the AppDomain, and waits 12 seconds before it takes it out of its table: the
        // AppDomain answers meanwhile, as under IIS
        var deciding = await WaitForAsync(host, text => Lines.Get(text, "shutdownReason") != "None", TimeSpan.FromSeconds(10));
        Assert.Equal(Lines.Get(before, "appDomain"), Lines.Get(deciding, "appDomain"));

        for (var burst = 0; burst < 3; burst++)
        {
            var texts = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => GetAsync(host)));
            Assert.All(texts, text => Assert.Equal(Lines.Get(before, "appDomain"), Lines.Get(text, "appDomain")));
        }

        // then a new AppDomain, under the same app ID
        var after = await WaitForAsync(host, text => Lines.Get(text, "greeting") == "edited", TimeSpan.FromSeconds(30));
        Assert.NotEqual(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
        Assert.Equal(Lines.Get(before, "appId"), Lines.Get(after, "appId"));
        Assert.Equal(Lines.Get(before, "codegenDir"), Lines.Get(after, "codegenDir"));
        Assert.Equal("None", Lines.Get(after, "shutdownReason"));
    }

    /// <summary>
    /// Requests <c>Echo.aspx</c>, failing the test unless it is answered with 200.
    /// </summary>
    static async Task<string> GetAsync(SiteHost host)
    {
        var response = await host.Client.GetAsync("/Echo.aspx");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// Requests <c>Echo.aspx</c> until <paramref name="done"/> says it changed, failing the test if any request fails, or
    /// it has not changed within <paramref name="timeout"/>.
    /// </summary>
    static async Task<string> WaitForAsync(SiteHost host, Func<string, bool> done, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var text = await GetAsync(host);
            if (done(text))
                return text;

            if (stopwatch.Elapsed > timeout)
                Assert.Fail($"Echo.aspx did not change within {timeout}.");

            await Task.Delay(50);
        }
    }

}
