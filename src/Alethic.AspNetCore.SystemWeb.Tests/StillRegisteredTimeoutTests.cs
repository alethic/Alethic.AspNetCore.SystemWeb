using System;
using System.Diagnostics;
using System.Net;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// How long an application waits for its last AppDomain, still registered under its app ID, as in the
/// <see cref="StillRegisteredTests"/>, to leave ASP.NET's table: here ASP.NET keeps it there longer than that.
/// </summary>
public sealed class StillRegisteredTimeoutTests
{

    [Fact]
    public async Task RequestWaitsTenSecondsAtMostForTheLastAppDomainAndNothingBacksOff()
    {
        var site = SiteHost.CopySite();
        try
        {
            // long enough that the AppDomain is still registered well after the first request has stopped waiting for it
            SiteHost.WaitOutChanges(site, 17);
            var sinceChange = new Stopwatch();
            var before = await StillRegisteredTests.LeaveRegisteredAsync(site, sinceChange);
            var stopped = sinceChange.Elapsed;

            await using var host = await SiteHost.StartAsync((app, _) => app.MapSystemWeb("/", site, options => options.StartImmediately = false));
            var started = sinceChange.Elapsed;

            // the first request waits for the AppDomain to leave ASP.NET's table, ten seconds at most, then gets 503
            var stopwatch = Stopwatch.StartNew();
            var first = await host.Client.GetAsync("/Echo.aspx");
            Assert.True(first.StatusCode == HttpStatusCode.ServiceUnavailable, $"The first request got {(int)first.StatusCode} after {stopwatch.Elapsed}; since the change, the first host stopped at {stopped}, the second started at {started}.");
            Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(9), $"The request waited only {stopwatch.Elapsed}.");

            // the next gets 503 at once, rather than waiting as long again
            stopwatch.Restart();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.Client.GetAsync("/Echo.aspx")).StatusCode);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"The second request took {stopwatch.Elapsed}.");

            // and once the AppDomain has left, a new one serves under the same app ID
            var after = await WaitForOkAsync(host, TimeSpan.FromSeconds(30));
            Assert.NotEqual(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
            Assert.Equal(Lines.Get(before, "appId"), Lines.Get(after, "appId"));

            // said once; and nothing failed, so nothing backed off
            Assert.Single(host.Log.Entries, entry => entry.StartsWith("Warning", StringComparison.Ordinal) && entry.Contains("was still registered under app ID"));
            Assert.DoesNotContain(host.Log.Entries, entry => entry.Contains("for the next"));
        }
        finally
        {
            SiteHost.Delete(site);
        }
    }

    /// <summary>
    /// Requests <c>Echo.aspx</c> until it is answered with 200, failing the test if anything but 503 comes first, or
    /// nothing within <paramref name="timeout"/>.
    /// </summary>
    static async Task<string> WaitForOkAsync(SiteHost host, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var response = await host.Client.GetAsync("/Echo.aspx");
            if (response.StatusCode == HttpStatusCode.OK)
                return await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            if (stopwatch.Elapsed > timeout)
                Assert.Fail($"Echo.aspx was not answered with 200 within {timeout}.");

            await Task.Delay(100);
        }
    }

}
