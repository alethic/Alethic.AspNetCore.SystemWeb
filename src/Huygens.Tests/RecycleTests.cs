using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Xunit;

namespace Huygens.Tests
{

    /// <summary>
    /// Changes to the site while it is served. Each test has its own copy.
    /// </summary>
    public sealed class RecycleTests
    {

        [Fact]
        public async Task EditedPageIsRecompiledInTheSameAppDomain()
        {
            await using var host = await SiteHost.StartAsync();
            var before = await host.Client.GetStringAsync("/Recompile.aspx");

            var file = Path.Combine(host.SitePath, "Recompile.aspx");
            File.WriteAllText(file, File.ReadAllText(file).Replace("ORIGINAL", "EDITED"));

            var after = await WaitForAsync(host, "/Recompile.aspx", text => Lines.Get(text, "marker") == "EDITED");

            Assert.Equal(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
        }

        [Fact]
        public async Task EditedWebConfigMovesRequestsToANewAppDomainWithoutFailures()
        {
            await using var host = await SiteHost.StartAsync();
            var before = await host.Client.GetStringAsync("/Echo.aspx");

            var file = Path.Combine(host.SitePath, "web.config");
            File.WriteAllText(file, File.ReadAllText(file).Replace("hello from web.config", "edited"));

            // concurrent requests while ASP.NET notices, unloads and Huygens creates the next AppDomain
            var failed = 0;
            for (var burst = 0; burst < 5; burst++)
            {
                var statuses = await Task.WhenAll(Enumerable.Range(0, 50).Select(async _ =>
                {
                    try
                    {
                        return (await host.Client.GetAsync("/Ping.ashx")).StatusCode;
                    }
                    catch (HttpRequestException)
                    {
                        return (HttpStatusCode)0;
                    }
                }));

                failed += statuses.Count(s => s != HttpStatusCode.OK);
            }

            var after = await WaitForAsync(host, "/Echo.aspx", text => Lines.Get(text, "greeting") == "edited");

            Assert.Equal(0, failed);
            Assert.NotEqual(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
        }

        [Fact]
        public async Task RequestRunningInTheOldAppDomainCompletes()
        {
            await using var host = await SiteHost.StartAsync();
            var before = await host.Client.GetStringAsync("/Echo.aspx");

            // runs synchronously on the calling thread for its whole length: a call into the AppDomain stays open
            using var longClient = host.CreateClient();
            var running = longClient.GetStringAsync("/Chunked.ashx?count=8&delay=300");
            await Task.Delay(500);

            var file = Path.Combine(host.SitePath, "web.config");
            File.WriteAllText(file, File.ReadAllText(file).Replace("hello from web.config", "edited"));

            var after = await WaitForAsync(host, "/Echo.aspx", text => Lines.Get(text, "greeting") == "edited");
            var text = await running;

            Assert.NotEqual(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));
            Assert.Equal(8, text.Split('\n').Count(l => l.StartsWith("chunk ", StringComparison.Ordinal)));
        }

        /// <summary>
        /// Requests a page until <paramref name="done"/> says it changed, failing the test if any request fails.
        /// </summary>
        static async Task<string> WaitForAsync(SiteHost host, string path, Func<string, bool> done)
        {
            var stopwatch = Stopwatch.StartNew();
            while (true)
            {
                var response = await host.Client.GetAsync(path);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);

                var text = await response.Content.ReadAsStringAsync();
                if (done(text))
                    return text;

                if (stopwatch.Elapsed > TimeSpan.FromSeconds(30))
                    Assert.Fail($"{path} did not change within 30 seconds.");

                await Task.Delay(50);
            }
        }

    }

}
