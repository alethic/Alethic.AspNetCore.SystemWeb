using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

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
                ["Name"] = "Kestrel",
                ["Go"] = "Go",
            });

            var response = await host.Client.PostAsync("/Default.aspx", form);
            html = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains($"<span id=\"Result\">Hello, Kestrel. Postback {n}.</span>", html);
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
        request.Headers.Add("X-SystemWeb", "yes");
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
        Assert.Equal("yes", Lines.Get(text, "header[X-SystemWeb]"));
        Assert.Equal("1", Lines.Get(text, "cookie[first]"));
        Assert.Equal("two", Lines.Get(text, "cookie[second]"));
        Assert.Equal("1", Lines.Get(text, "form[alpha]"));
        Assert.Equal("two words", Lines.Get(text, "form[beta]"));
        Assert.Equal("alpha=1&beta=two+words", Lines.Get(text, "body"));
        Assert.Equal("True", Lines.Get(text, "isLocal"));
    }

    [Theory]
    [InlineData("GET", "/virtual.axd/extra")]
    [InlineData("POST", "/virtual.axd/extra")]
    [InlineData("GET", "/located.feed/extra")]
    public async Task PathInfoSplitsAtAHandlerWithNoFile(string method, string path)
    {
        var name = path.Split('/')[1];
        Assert.False(File.Exists(Path.Combine(host.SitePath, name)), $"{name} must not exist for this case to mean anything.");

        // ASP.NET picks a handler by the end of the file path: were the path info left on it, the test site's handler,
        // which forbids, would never be asked, and the static file handler would answer 404, or 405 to a POST. The
        // handler for located.feed applies only there, and none of ASP.NET's own matches its name, as *.axd matches
        // virtual.axd
        var response = await host.Client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ApplicationServiceTakesItsMethodFromPathInfo()
    {
        // ASP.NET's own web.config maps *_AppService.axd, for which there is no file, to ASP.NET AJAX, which calls the
        // method the path info names; the test site turns the authentication service on
        var request = new HttpRequestMessage(HttpMethod.Post, "/Authentication_JSON_AppService.axd/IsLoggedIn");
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

        var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"d\":false}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task FolderNamedLikeAHandlerServesItsFiles()
    {
        // ASP.NET's own web.config maps *.axd, but a folder is no handler's
        var response = await host.Client.GetAsync("/assets.axd/file.txt");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("dotted-folder-marker", await response.Content.ReadAsStringAsync());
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

#if NET
    [Fact]
    public async Task Http2CarriesBodiesWithoutALength()
    {
        await using var http2 = await SiteHost.StartAsync(http2: true);

        // HTTP/2 has no chunked coding, so a body may come without a length; ASP.NET gets it with one
        var put = await SendHttp2Async(http2, HttpMethod.Put, "/Echo.aspx", new UnknownLengthContent("{\"json\":true}"));
        Assert.Equal("PUT", Lines.Get(put, "method"));
        Assert.Equal("{\"json\":true}", Lines.Get(put, "body"));
        Assert.Equal("13", Lines.Get(put, "header[Content-Length]"));

        // a request that ends with its headers has no body, and gets no length
        var get = await SendHttp2Async(http2, HttpMethod.Get, "/Echo.aspx", null);
        Assert.Equal("", Lines.Get(get, "body"));
        Assert.Null(Lines.Get(get, "header[Content-Length]"));

        // ASP.NET frames the chunks of a flushed response itself only over HTTP/1.1
        var flushed = await SendHttp2Async(http2, HttpMethod.Get, "/Chunked.ashx?count=2&delay=0", null);
        Assert.Matches("^chunk 1 written at [^\n]+\nchunk 2 written at [^\n]+\n$", flushed);
    }

    /// <summary>
    /// Sends a request over HTTP/2, which a client speaks without TLS only when told to speak nothing else.
    /// </summary>
    static async Task<string> SendHttp2Async(SiteHost server, HttpMethod method, string target, HttpContent? content)
    {
        var request = new HttpRequestMessage(method, target) { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact, Content = content };
        using var response = await server.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpVersion.Version20, response.Version);
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// A body whose length the client can't tell before it sends it, as from a stream it reads as it goes.
    /// </summary>
    sealed class UnknownLengthContent : HttpContent
    {

        readonly byte[] data;

        public UnknownLengthContent(string text)
        {
            data = Encoding.UTF8.GetBytes(text);
            Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(data, 0, data.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

    }
#endif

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

    /// <summary>
    /// What the test site's files in <c>App_Data</c>, <c>bin</c> and <c>folder\bin</c> hold.
    /// </summary>
    const string HiddenMarker = "hidden-segment-marker";

    [Theory]
    [InlineData("/bin/secret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/BIN/secret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/App_Data/secret.txt", @"App_Data\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/folder/bin/secret.txt", @"folder\bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/folder/BIN/secret.txt", @"folder\bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/bin%5Csecret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/BIN%5csecret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/App_Data%5Csecret.txt", @"App_Data\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/folder%5Cbin%5Csecret.txt", @"folder\bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/folder/bin%5Csecret.txt", @"folder\bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/folder%5C..%5Cbin%5Csecret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/bin./secret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/bin::$INDEX_ALLOCATION/secret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/web.config", "web.config", HttpStatusCode.Forbidden)]
    public async Task ProtectedPathsAreNotServed(string path, string file, HttpStatusCode expected)
    {
        Assert.True(File.Exists(Path.Combine(host.SitePath, file)), $"{file} must exist for this case to mean anything.");

        var response = await host.Client.GetAsync(path);
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(expected, response.StatusCode);
        Assert.DoesNotContain(HiddenMarker, Encoding.UTF8.GetString(body));
    }

    [Fact]
    public async Task LibraryIsFoundByNameInTheFileTheHostLoaded()
    {
        // ASP.NET's AppDomain looks for an assembly by name only in the GAC and in the site's bin, which the library leaves
        // alone; its own handler answers, with the file in the systemweb folder beside the host
        var text = await host.Client.GetStringAsync("/ShimByName.aspx");

        var expected = Path.Combine(AppContext.BaseDirectory, "systemweb", "Alethic.AspNetCore.SystemWeb.Shim.dll");
        Assert.Equal(Path.GetFullPath(expected), Lines.Get(text, "location"), ignoreCase: true);
    }

    [Theory]
    [InlineData("/folder%5Cindex.html", "/folder/index.html")]
    [InlineData("/folder%5C", "/folder/")]
    public async Task BackslashSeparatesSegments(string path, string canonical)
    {
        // ASP.NET Core routed the request on the path with its backslash: it is served once routed on the canonical one
        var response = await host.Client.GetAsync(path);
        Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
        Assert.Equal(canonical, response.Headers.Location?.OriginalString);

        var followed = await host.Client.GetAsync(canonical);
        Assert.Equal(HttpStatusCode.OK, followed.StatusCode);
        Assert.Contains("folder-index-marker", await followed.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("GET", HttpStatusCode.MovedPermanently)]
    [InlineData("HEAD", HttpStatusCode.MovedPermanently)]
    [InlineData("POST", (HttpStatusCode)308)]
    [InlineData("DELETE", (HttpStatusCode)308)]
    public async Task RedirectToTheCanonicalPathKeepsTheMethod(string method, HttpStatusCode expected)
    {
        // a client may follow a 301 with GET, where a 308 keeps the method and the body
        var request = new HttpRequestMessage(new HttpMethod(method), "/folder%5Cindex.html?x=1");
        if (method == "POST")
            request.Content = new StringContent("a=1", Encoding.UTF8, "application/x-www-form-urlencoded");

        var response = await host.Client.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("/folder/index.html?x=1", response.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("//evil.example%5C..")]
    [InlineData("/%5Cevil.example%5C..")]
    [InlineData("//evil.example/..%5C")]
    public async Task RedirectStaysOnTheSite(string target)
    {
        var response = await RawHttp.GetAsync(host.Address, target);

        // a Location starting with // or /\ is a URL on another host; the site's own root is /
        if (response.Headers.TryGetValue("Location", out var location))
            Assert.Matches(@"^/([^/\\]|$)", location);
    }

    [Fact]
    public async Task FolderRedirectGoesToTheCanonicalPath()
    {
        var response = await RawHttp.GetAsync(host.Address, "//folder");

        Assert.Equal(301, response.Status);
        Assert.Equal("/folder/", response.Headers["Location"]);
    }

    [Fact]
    public async Task PathOutsideTheSiteIsNotProbed()
    {
        // the Windows folder exists wherever the tests run: probing it would answer 301
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var drive = windows.Substring(0, 2);
        var rest = windows.Substring(3);

        // ASP.NET answers a ':' in a path itself
        var slashed = $"/{drive}/{rest.Replace('\\', '/')}";
        Assert.NotEqual(301, (await RawHttp.GetAsync(host.Address, slashed)).Status);

        // with backslashes, the path goes to its canonical form, the one above, and not to a folder's, with a slash
        var backslashed = await RawHttp.GetAsync(host.Address, $"/{drive}%5C{rest.Replace("\\", "%5C")}");
        Assert.Equal(301, backslashed.Status);
        Assert.Equal(slashed, backslashed.Headers["Location"]);

        // the site's copy is in the temporary folder: twelve levels up would be its drive's root
        Assert.Equal(400, (await RawHttp.GetAsync(host.Address, "/" + string.Concat(Enumerable.Repeat("..%5C", 12)) + rest.Replace("\\", "%5C"))).Status);
    }

    [Fact]
    public async Task InvalidFileNameCharacterReachesAspNet()
    {
        // .NET Framework's path APIs throw for '<'; ASP.NET refuses it in a path itself
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.GetAsync("/Echo.aspx/a%3Cb")).StatusCode);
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

    [Fact(Timeout = 60_000)]
    public async Task FlushedOutputArrivesIncrementally()
    {
        const int count = 4;
        var token = TestContext.Current.CancellationToken;
        var steps = $"/Stepped.ashx?token={Guid.NewGuid():N}";

        // HttpClient's timeout covers only the headers here; the test's own Timeout bounds the body
        using var response = await host.Client.GetAsync($"{steps}&count={count}", HttpCompletionOption.ResponseHeadersRead, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());

        // the handler writes each next line only once this one has been read: a response held back until its end
        // would end in a timeout line, where a starved thread pool only slows the lines down
        var lines = new List<string>();
        while (await ReadLineAsync(reader, token) is { } line)
        {
            lines.Add(line);
            if (lines.Count < count)
                Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync($"{steps}&release=1", token)).StatusCode);
        }

        Assert.Equal(Enumerable.Range(1, count).Select(i => $"chunk {i}").ToArray(), lines.ToArray());
    }

    /// <summary>
    /// Reads a line, giving up once <paramref name="token"/> is cancelled. .NET Framework's reader takes no token; there
    /// the test's timeout ends the test, and the read ends when the server stops.
    /// </summary>
    static async Task<string?> ReadLineAsync(StreamReader reader, CancellationToken token)
    {
#if NET
        return await reader.ReadLineAsync(token);
#else
        return await reader.ReadLineAsync();
#endif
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
