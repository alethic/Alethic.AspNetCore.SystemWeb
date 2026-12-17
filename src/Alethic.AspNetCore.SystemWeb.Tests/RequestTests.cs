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
        Assert.Equal("/Echo.aspx/extra", Lines.Get(text, "serverVariable[PATH_INFO]"));
        Assert.Equal("/Echo.aspx", Lines.Get(text, "serverVariable[SCRIPT_NAME]"));
        Assert.Equal("/Echo.aspx", Lines.Get(text, "serverVariable[URL]"));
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
    [InlineData("/%5Cbin%5Csecret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/x/..%5Cbin/secret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/.%5Cbin/secret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("//bin/secret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/App_Data//secret.txt", @"App_Data\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/folder//bin/secret.txt", @"folder\bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/bin%2Fsecret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/folder%2F..%2fbin/secret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/bin./secret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/bin::$INDEX_ALLOCATION/secret.txt", @"bin\secret.txt", HttpStatusCode.NotFound)]
    [InlineData("/web.config", "web.config", HttpStatusCode.Forbidden)]
    public async Task ProtectedPathsAreNotServed(string path, string file, HttpStatusCode expected)
    {
        Assert.True(File.Exists(Path.Combine(host.SitePath, file)), $"{file} must exist for this case to mean anything.");

        // sent as written: a client would take //bin for a host
        var response = await RawHttp.GetAsync(host.Address, path);

        Assert.Equal((int)expected, response.Status);
        Assert.DoesNotContain(HiddenMarker, Encoding.UTF8.GetString(response.Body));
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
    [InlineData("/folder%5Cindex.html")]
    [InlineData("/folder%5C")]
    [InlineData("//folder/index.html")]
    [InlineData("/folder//index.html")]
    [InlineData("/folder//")]
    [InlineData("/x/..%5Cfolder/index.html")]
    [InlineData("/folder/x//..%5Cindex.html")]
    [InlineData("//evil.example%5C..%5Cfolder/")]
    [InlineData("/folder%2Findex.html")]
    [InlineData("/x%2F..%2ffolder/index.html")]
    [InlineData("/folder%2F")]
    [InlineData("/folder%5C.")]
    [InlineData("/folder/x%5C..")]
    [InlineData("/folder%2Findex.html?x=%252F")]
    public async Task PathThatIsNotCanonicalIsServedInPlace(string target)
    {
        // as IIS serves the URL HTTP.sys made canonical: a backslash and an escaped slash separate segments, empty and
        // '.' segments go, and a '..' takes the segment before it. A folder's URL with its slash, which a '.' or '..' at
        // the end leaves, gets the default document
        var response = await RawHttp.GetAsync(host.Address, target);

        Assert.Equal(200, response.Status);
        Assert.False(response.Headers.ContainsKey("Location"));
        Assert.Contains("folder-index-marker", Encoding.UTF8.GetString(response.Body));

        var head = await RawHttp.SendAsync(host.Address, "HEAD", target);
        Assert.Equal(200, head.Status);
        Assert.Equal(response.Headers["Content-Length"], head.Headers["Content-Length"]);
        Assert.Empty(head.Body);
    }

    [Theory]
    [InlineData("GET", "//Echo.aspx/extra?a=1")]
    [InlineData("POST", "//Echo.aspx/extra?a=1")]
    [InlineData("GET", "/Echo.aspx%5Cextra?a=1")]
    [InlineData("POST", "/folder%5C..%5CEcho.aspx//extra?a=1")]
    [InlineData("PUT", "/x/..%5CEcho.aspx/extra?a=1")]
    [InlineData("DELETE", "/.%5CEcho.aspx/extra?a=1")]
    [InlineData("PATCH", "//Echo.aspx/extra?a=1")]
    [InlineData("OPTIONS", "/Echo.aspx%5Cextra?a=1")]
    [InlineData("GET", "/Echo.aspx%2Fextra?a=1")]
    [InlineData("POST", "/x%2F..%5CEcho.aspx%2fextra?a=1")]
    public async Task PathThatIsNotCanonicalReachesAspNetAsIisWouldHandIt(string method, string target)
    {
        // a body with every method but GET, which ASP.NET must read as it came
        var form = method == "GET" ? null : "alpha=1";
        var response = await RawHttp.SendAsync(host.Address, method, target, form);
        var text = Encoding.UTF8.GetString(response.Body);

        // the canonical path throughout, in the raw URL too
        Assert.Equal(200, response.Status);
        Assert.Equal(method, Lines.Get(text, "method"));
        Assert.Equal("/Echo.aspx/extra", Lines.Get(text, "path"));
        Assert.Equal("/Echo.aspx", Lines.Get(text, "filePath"));
        Assert.Equal("/extra", Lines.Get(text, "pathInfo"));
        Assert.Equal("/Echo.aspx/extra?a=1", Lines.Get(text, "rawUrl"));
        Assert.Equal(new Uri(host.Address, "/Echo.aspx/extra?a=1").ToString(), Lines.Get(text, "url"));
        Assert.Equal(Path.Combine(host.SitePath, "Echo.aspx"), Lines.Get(text, "physicalPath"), ignoreCase: true);
        Assert.Equal("/Echo.aspx/extra", Lines.Get(text, "serverVariable[PATH_INFO]"));
        Assert.Equal("/Echo.aspx", Lines.Get(text, "serverVariable[SCRIPT_NAME]"));
        Assert.Equal("/Echo.aspx", Lines.Get(text, "serverVariable[URL]"));
        Assert.Equal("1", Lines.Get(text, "query[a]"));
        Assert.Equal(form ?? "", Lines.Get(text, "body"));
    }

    [Theory]
    [InlineData("//Echo.aspx", "/Echo.aspx")]
    [InlineData("/\\/Echo.aspx", "/Echo.aspx")]
    [InlineData("//example.com/..%5CEcho.aspx", "/Echo.aspx")]
    [InlineData("//example.com/%2e%2E/Echo.aspx", "/Echo.aspx")]
    [InlineData("/x/./%2E./Echo.aspx", "/Echo.aspx")]
    [InlineData("/Echo.aspx%5C%C3%A9%20%23", "/Echo.aspx/%C3%A9%20%23")]
    [InlineData("/Echo.aspx/a%2c%20..", "/Echo.aspx/a%2c%20..")]
    [InlineData("{site}/Echo.aspx", "/Echo.aspx")]
    [InlineData("{site}//Echo.aspx%5C%C3%A9%20%23", "/Echo.aspx/%C3%A9%20%23")]
    public async Task PageThatRedirectsToItsRawUrlStaysOnTheSite(string target, string expected)
    {
        // a client takes what follows // for a host, and a backslash for a slash. The path's other escapes, and the query,
        // stay as sent; the last two targets come with the site's own host, as HTTP/1.1 allows
        const string query = "?redirect=raw&a=//%2F%5C%20";
        var response = await RawHttp.GetAsync(host.Address, target.Replace("{site}", host.Address.GetLeftPart(UriPartial.Authority)) + query);

        Assert.Equal(302, response.Status);
        Assert.Equal(expected + query, response.Headers["Location"]);
    }

    [Theory]
    [InlineData("/Echo.aspx/folder%5Cpage")]
    [InlineData("/Echo.aspx/folder%2Fpage")]
    [InlineData("/x/..%5CEcho.aspx/folder/page%5C")]
    public async Task RelativeRedirectStartsFromTheCanonicalUrl(string target)
    {
        var response = await RawHttp.GetAsync(host.Address, target + "?redirect=relative");

        Assert.Equal(302, response.Status);
        Assert.Equal(target.EndsWith("page", StringComparison.Ordinal) ? "/Echo.aspx/folder/Other.aspx" : "/Echo.aspx/folder/page/Other.aspx", response.Headers["Location"]);
    }

    [Theory]
    [InlineData("/Echo.aspx/a//../b", "/Echo.aspx/a/b")]
    [InlineData("/Echo.aspx/a/b//.././%2E%2e/c", "/Echo.aspx/a/c")]
    [InlineData("/Echo.aspx/a%5Cb/../c", "/Echo.aspx/c")]
    [InlineData("/Echo.aspx/a/b%2Fc/%2e.", "/Echo.aspx/a/")]
    [InlineData("/a%2Fb%2Fc/../../Echo.aspx", "/Echo.aspx")]
    [InlineData("{site}/Echo.aspx/a//../b", "/Echo.aspx/a/b")]
    [InlineData("{site}/Echo.aspx/a\\b/../c", "/Echo.aspx/a/c")]
    [InlineData("{site}/Echo.aspx/a%5C%5C../b%2Fc", "/Echo.aspx/b/c")]
    [InlineData("{site}/../Echo.aspx/a", "/Echo.aspx/a")]
    [InlineData("{site}/Echo.aspx/a/%/%2e%2E/b", "/Echo.aspx/a/b")]
    public async Task RawUrlNamesThePathThatIsServed(string target, string path)
    {
        // Kestrel has a '..' take an empty segment, and a%5Cb whole, where HTTP.sys drops the first before it resolves any
        // and takes the second for two; a whole URL it has Uri resolve. An application that checks the raw URL must see
        // what Kestrel made of it
        var response = await RawHttp.GetAsync(host.Address, target.Replace("{site}", host.Address.GetLeftPart(UriPartial.Authority)) + "?a=1");
        var text = Encoding.UTF8.GetString(response.Body);

        Assert.Equal(path, Lines.Get(text, "path"));
        Assert.Equal(path + "?a=1", Lines.Get(text, "rawUrl"));
    }

    [Fact]
    public async Task OptionsForTheWholeServerAsksTheRoot()
    {
        // its target is a *, which ASP.NET refuses as a raw URL
        var response = await RawHttp.SendAsync(host.Address, "OPTIONS", "*");

        Assert.Equal(200, response.Status);
        Assert.Contains("__VIEWSTATE", Encoding.UTF8.GetString(response.Body));
    }

    [Theory]
    [InlineData("/Echo.aspx/extra/", "/extra/")]
    [InlineData("/Echo.aspx/extra%5C", "/extra/")]
    [InlineData("/Echo.aspx/extra%2F", "/extra/")]
    [InlineData("/Echo.aspx/extra%5C.", "/extra/")]
    [InlineData("/Echo.aspx/extra/x%5C..", "/extra/")]
    [InlineData("/Echo.aspx/extra%5C..", "/")]
    [InlineData("/Echo.aspx%5C.%5Cextra", "/extra")]
    public async Task PathInfoKeepsTheSlashAtItsEnd(string target, string pathInfo)
    {
        var text = Encoding.UTF8.GetString((await RawHttp.GetAsync(host.Address, target)).Body);

        Assert.Equal("/Echo.aspx" + pathInfo, Lines.Get(text, "path"));
        Assert.Equal("/Echo.aspx", Lines.Get(text, "filePath"));
        Assert.Equal(pathInfo, Lines.Get(text, "pathInfo"));
    }

    [Theory]
    [InlineData("/folder%252Findex.html")]
    [InlineData("/folder%25%32%46index.html")]
    [InlineData("/folder%252F..%2Ffolder/index.html")]
    [InlineData("/folder%%32Findex.html")]
    [InlineData("/folder%2%46index.html")]
    public async Task OnlyAnEscapedSlashIsTakenForOne(string target)
    {
        // Kestrel decodes these to the %2F it leaves an escaped slash as; ASP.NET refuses a percent sign in a path
        Assert.Equal(400, (await RawHttp.GetAsync(host.Address, target)).Status);
    }

    [Theory]
    [InlineData("//folder")]
    [InlineData("/%5Cfolder")]
    [InlineData("/%2Ffolder")]
    [InlineData("/x/..%5Cfolder")]
    [InlineData("//evil.example%5C..%5Cfolder")]
    [InlineData("/%5Cevil.example%5C..%5Cfolder")]
    [InlineData("//evil.example/..%5Cfolder")]
    public async Task FolderRedirectGoesToTheCanonicalPath(string target)
    {
        var response = await RawHttp.GetAsync(host.Address, target + "?x=1");

        // never to a URL on another host, as one starting with // or /\ would be
        Assert.Equal(301, response.Status);
        Assert.Equal("/folder/?x=1", response.Headers["Location"]);
    }

    [Fact]
    public async Task PathOutsideTheSiteIsNotProbed()
    {
        // the Windows folder exists wherever the tests run: probing it would answer 301
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var drive = windows.Substring(0, 2);
        var rest = windows.Substring(3);

        // ASP.NET answers a ':' in a path itself
        var slashed = await RawHttp.GetAsync(host.Address, $"/{drive}/{rest.Replace('\\', '/')}");
        Assert.NotEqual(301, slashed.Status);

        // with backslashes, the path is served as its canonical form, the one above, and not redirected as a folder
        var backslashed = await RawHttp.GetAsync(host.Address, $"/{drive}%5C{rest.Replace("\\", "%5C")}");
        Assert.Equal(slashed.Status, backslashed.Status);

        // the site's copy is in the temporary folder: twelve levels up would be its drive's root. ASP.NET, which refuses a
        // percent sign in a path with a page that says so, never gets these
        foreach (var separator in new[] { "%5C", "%2F" })
        {
            var above = await RawHttp.GetAsync(host.Address, "/" + string.Concat(Enumerable.Repeat(".." + separator, 12)) + rest.Replace("\\", separator));
            Assert.Equal(400, above.Status);
            Assert.Empty(above.Body);
        }
    }

    [Theory]
    [InlineData("/../folder/index.html")]
    [InlineData("/%2e%2E/folder/index.html")]
    [InlineData("/folder//../../folder/index.html")]
    [InlineData("/../folder")]
    [InlineData("/..")]
    public async Task UrlThatClimbsAboveTheRootIsRefused(string target)
    {
        // HTTP.sys refuses it too; Kestrel drops a '..' at the root, and would have these served
        var response = await RawHttp.GetAsync(host.Address, target);

        Assert.Equal(400, response.Status);
        Assert.Empty(response.Body);
    }

    [Theory]
    [InlineData(256, "", false)]
    [InlineData(256, "/", true)]
    [InlineData(257, "", true)]
    public async Task PathOfTooManySegmentsNeverReachesAspNet(int segments, string end, bool refused)
    {
        // HTTP.sys's limit; ASP.NET would take minutes over a few thousand. It refuses these itself, as too long, with a
        // page that says so
        var response = await RawHttp.GetAsync(host.Address, string.Concat(Enumerable.Repeat("/a", segments)) + end);

        Assert.Equal(400, response.Status);
        Assert.Equal(refused, response.Body.Length == 0);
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
