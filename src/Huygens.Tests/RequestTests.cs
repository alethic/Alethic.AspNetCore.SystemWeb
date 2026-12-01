using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using Xunit;

namespace Huygens.Tests
{

    /// <summary>
    /// Requests against the root application, none of which change the site.
    /// </summary>
    public sealed class RequestTests : IClassFixture<SharedSiteFixture>
    {

        readonly SiteHost host;

        public RequestTests(SharedSiteFixture fixture)
        {
            host = fixture.Host;
        }

        [Fact]
        public async Task WebFormsPageRendersInTheClassicPipeline()
        {
            var response = await host.Client.GetAsync("/Default.aspx");
            var html = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("__VIEWSTATE", html);
            Assert.Contains("integrated pipeline: False", html);
        }

        [Fact]
        public async Task PostbackCarriesViewState()
        {
            var html = await host.Client.GetStringAsync("/Default.aspx");
            for (var n = 1; n <= 2; n++)
            {
                var form = new FormUrlEncodedContent(new Dictionary<string, string>()
                {
                    ["__VIEWSTATE"] = HiddenField(html, "__VIEWSTATE"),
                    ["__VIEWSTATEGENERATOR"] = HiddenField(html, "__VIEWSTATEGENERATOR"),
                    ["__EVENTVALIDATION"] = HiddenField(html, "__EVENTVALIDATION"),
                    ["Name"] = "Huygens",
                    ["Go"] = "Go",
                });

                var response = await host.Client.PostAsync("/Default.aspx", form);
                html = await response.Content.ReadAsStringAsync();

                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Contains($"<span id=\"Result\">Hello, Huygens. Postback {n}.</span>", html);
            }
        }

        static string HiddenField(string html, string name)
        {
            var match = Regex.Match(html, $"id=\"{name}\" value=\"([^\"]*)\"");
            Assert.True(match.Success, $"No {name} in the page.");
            return WebUtility.HtmlDecode(match.Groups[1].Value);
        }

        [Fact]
        public async Task RequestReachesAspNetIntact()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/Echo.aspx/extra?a=1&b=two%20words");
            request.Headers.Add("X-Huygens", "yes");
            request.Headers.Add("Cookie", "first=1; second=two");
            request.Content = new StringContent("alpha=1&beta=two+words", Encoding.UTF8, "application/x-www-form-urlencoded");

            var response = await host.Client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("POST", Lines.Get(text, "method"));
            Assert.Equal("/Echo.aspx/extra", Lines.Get(text, "path"));
            Assert.Equal("/Echo.aspx", Lines.Get(text, "filePath"));
            Assert.Equal("/extra", Lines.Get(text, "pathInfo"));
            Assert.Equal("/Echo.aspx/extra?a=1&b=two%20words", Lines.Get(text, "rawUrl"));
            Assert.Equal(new Uri(host.Address, "/Echo.aspx/extra?a=1&b=two words").ToString(), Lines.Get(text, "url"));
            Assert.Equal("1", Lines.Get(text, "query[a]"));
            Assert.Equal("two words", Lines.Get(text, "query[b]"));
            Assert.Equal("yes", Lines.Get(text, "header[X-Huygens]"));
            Assert.Equal("1", Lines.Get(text, "cookie[first]"));
            Assert.Equal("two", Lines.Get(text, "cookie[second]"));
            Assert.Equal("1", Lines.Get(text, "form[alpha]"));
            Assert.Equal("two words", Lines.Get(text, "form[beta]"));
            Assert.Equal("alpha=1&beta=two+words", Lines.Get(text, "body"));
            Assert.Equal("True", Lines.Get(text, "isLocal"));
        }

        [Fact]
        public async Task ChunkedRequestBodyArrivesWithALength()
        {
            var request = new HttpRequestMessage(HttpMethod.Put, "/Echo.aspx");
            request.Content = new StringContent("{\"json\":true}", Encoding.UTF8, "application/json");
            request.Headers.TransferEncodingChunked = true;

            var text = await (await host.Client.SendAsync(request)).Content.ReadAsStringAsync();

            Assert.Equal("PUT", Lines.Get(text, "method"));
            Assert.Equal("{\"json\":true}", Lines.Get(text, "body"));
            Assert.Equal("13", Lines.Get(text, "header[Content-Length]"));
        }

        [Fact]
        public async Task SessionStateLastsAcrossRequests()
        {
            using var client = host.CreateClient(cookies: true);
            var first = await client.GetStringAsync("/Session.aspx");
            var second = await client.GetStringAsync("/Session.aspx");
            using var other = host.CreateClient(cookies: true);
            var third = await other.GetStringAsync("/Session.aspx");

            Assert.Equal("1", Lines.Get(first, "count"));
            Assert.Equal("2", Lines.Get(second, "count"));
            Assert.Equal(Lines.Get(first, "session"), Lines.Get(second, "session"));
            Assert.Equal("1", Lines.Get(third, "count"));
            Assert.NotEqual(Lines.Get(first, "session"), Lines.Get(third, "session"));
        }

        [Fact]
        public async Task RedirectSendsLocation()
        {
            var response = await host.Client.GetAsync("/Redirect.aspx");

            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            Assert.Equal("/Echo.aspx?from=redirect", response.Headers.Location?.OriginalString);
        }

        [Fact]
        public async Task StaticFileIsServedWithCaching()
        {
            var response = await host.Client.GetAsync("/static.html");
            var text = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("static-file-marker", text);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(new FileInfo(Path.Combine(host.SitePath, "static.html")).Length, response.Content.Headers.ContentLength);
            Assert.NotNull(response.Headers.ETag);

            var conditional = new HttpRequestMessage(HttpMethod.Get, "/static.html");
            conditional.Headers.IfNoneMatch.Add(response.Headers.ETag!);
            Assert.Equal(HttpStatusCode.NotModified, (await host.Client.SendAsync(conditional)).StatusCode);
        }

        [Theory]
        [InlineData("/bin/Huygens.SystemWeb.dll", HttpStatusCode.NotFound)]
        [InlineData("/BIN/Huygens.SystemWeb.dll", HttpStatusCode.NotFound)]
        [InlineData("/App_Data/anything", HttpStatusCode.NotFound)]
        [InlineData("/folder/bin/anything", HttpStatusCode.NotFound)]
        [InlineData("/web.config", HttpStatusCode.Forbidden)]
        public async Task ProtectedPathsAreNotServed(string path, HttpStatusCode expected)
        {
            Assert.Equal(expected, (await host.Client.GetAsync(path)).StatusCode);
        }

        [Fact]
        public async Task FolderServesItsDefaultDocument()
        {
            var root = await host.Client.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, root.StatusCode);
            Assert.Contains("__VIEWSTATE", await root.Content.ReadAsStringAsync());

            var folder = await host.Client.GetAsync("/folder/");
            Assert.Equal(HttpStatusCode.OK, folder.StatusCode);
            Assert.Contains("folder-index-marker", await folder.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task FolderWithoutSlashRedirects()
        {
            var response = await host.Client.GetAsync("/folder?x=1");

            Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
            Assert.Equal("/folder/?x=1", response.Headers.Location?.OriginalString);
        }

        [Fact]
        public async Task FlushedOutputArrivesIncrementally()
        {
            const int count = 4;
            const int delay = 400;

            var stopwatch = Stopwatch.StartNew();
            var response = await host.Client.GetAsync($"/Chunked.ashx?count={count}&delay={delay}", HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());

            var arrivals = new List<long>();
            var lines = new List<string>();
            while (await reader.ReadLineAsync() is { } line)
            {
                arrivals.Add(stopwatch.ElapsedMilliseconds);
                lines.Add(line);
            }

            Assert.Equal(count, lines.Count);
            Assert.All(lines, l => Assert.StartsWith("chunk ", l));
            Assert.True(arrivals[count - 1] - arrivals[0] >= (count - 1) * delay * 0.8, $"Lines arrived at {string.Join(", ", arrivals)} ms: not one by one.");
        }

        [Fact]
        public async Task IntegratedPipelineApisAreUnavailable()
        {
            var text = await host.Client.GetStringAsync("/Classic.aspx");

            Assert.Contains("HttpRuntime.UsingIntegratedPipeline => ok: False", text);
            Assert.Contains("Response.Headers => PlatformNotSupportedException", text);
            Assert.Contains("HostingEnvironment.QueueBackgroundWorkItem => ok: queued", text);
        }

    }

}
