using System;
using System.Diagnostics;
using System.Net;
using System.Threading.Tasks;

using Xunit;

namespace Huygens.Tests
{

    /// <summary>
    /// Where an application is mapped, and stopping it.
    /// </summary>
    public sealed class HostingTests
    {

        [Fact]
        public async Task ApplicationServesAtItsVirtualPath()
        {
            await using var host = await SiteHost.StartAsync("/legacy");

            var text = await host.Client.GetStringAsync("/legacy/Echo.aspx/extra?a=1");
            Assert.Equal("/legacy/Echo.aspx/extra", Lines.Get(text, "path"));
            Assert.Equal("/legacy/Echo.aspx", Lines.Get(text, "filePath"));
            Assert.Equal("/extra", Lines.Get(text, "pathInfo"));
            Assert.Equal("1", Lines.Get(text, "query[a]"));

            var root = await host.Client.GetAsync("/legacy/");
            Assert.Equal(HttpStatusCode.OK, root.StatusCode);
            Assert.Contains("__VIEWSTATE", await root.Content.ReadAsStringAsync());

            var redirect = await host.Client.GetAsync("/legacy/Redirect.aspx");
            Assert.Equal("/legacy/Echo.aspx?from=redirect", redirect.Headers.Location?.OriginalString);

            Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/Echo.aspx")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/legacy/bin/Huygens.SystemWeb.dll")).StatusCode);
        }

        [Fact]
        public async Task StoppingUnloadsPromptly()
        {
            var host = await SiteHost.StartAsync();
            Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/Ping.ashx")).StatusCode);

            var stopwatch = Stopwatch.StartNew();
            await host.StopAsync();
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Stopping took {stopwatch.Elapsed}.");

            await host.DisposeAsync();
        }

    }

}
