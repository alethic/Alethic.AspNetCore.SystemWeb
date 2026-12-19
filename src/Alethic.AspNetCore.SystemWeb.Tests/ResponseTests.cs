using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// How ASP.NET's response reaches the client: the status line, headers Kestrel refuses, responses that cannot have a
/// body, a response Kestrel refuses to write, and one ASP.NET ends by closing the connection.
/// </summary>
public sealed class ResponseTests : IClassFixture<SharedSiteFixture>
{

    readonly SiteHost host;

    public ResponseTests(SharedSiteFixture fixture)
    {
        host = fixture.Host;
    }

    [Theory]
    [InlineData("Unknown%20product", "HTTP/1.1 400 Unknown product")]
    [InlineData("a%0D%0AX-Injected:%201", "HTTP/1.1 400 Bad Request")]
    [InlineData("P%C3%A1gina", "HTTP/1.1 400 Bad Request")]
    public async Task StatusDescriptionIsTheReasonPhraseOnlyIfItFits(string description, string statusLine)
    {
        var response = await RawHttp.GetAsync(host.Address, $"/Respond.ashx?status=400&description={description}&body=done");

        // a CR or LF would split the response; anything but visible ASCII, spaces and tabs gets the standard phrase
        Assert.Equal(statusLine, response.StatusLine);
        Assert.False(response.Headers.ContainsKey("X-Injected"));
        Assert.StartsWith("text/plain", response.Headers["Content-Type"]);
        Assert.Equal("done", Encoding.UTF8.GetString(response.Body));
    }

    [Fact]
    public async Task FlushBegunInAStageOfAPageMayEndAfterIt()
    {
        // ASP.NET flushes there and then, as it may abort the thread in a page's own stages, and has a result of its own for that
        File.WriteAllText(Path.Combine(host.SitePath, "Staged.aspx"), """
            <%@ Page Language="C#" Async="true" %>
            <script runat="server">
                void Page_Load(object sender, EventArgs e)
                {
                    Response.Write("begun ");
                    IAsyncResult flush = Response.BeginFlush(null, null);
                    RegisterAsyncTask(new PageAsyncTask(async () =>
                    {
                        await System.Threading.Tasks.Task.Delay(1);
                        Response.EndFlush(flush);
                        Response.Write("ended ");
                    }));
                }
            </script>
            """);
        Assert.StartsWith("begun ended ", await host.Client.GetStringAsync("/Staged.aspx"));
    }

    [Theory]
    [InlineData("header=Content-Disposition&value=attachment%3B%20filename%3DR%C3%A9sum%C3%A9.pdf", "Content-Disposition", false)]
    [InlineData("header=Content-Disposition&value=attachment%3B%20filename%3DR%C3%A9sum%C3%A9.pdf", "Content-Disposition", true)]
    [InlineData("cookie=user&cookieValue=Jos%C3%A9", "Set-Cookie", false)]
    [InlineData("cookie=user&cookieValue=Jos%C3%A9", "Set-Cookie", true)]
    public async Task HeaderKestrelRefusesIsDroppedAndTheRestGoesOut(string query, string header, bool flush)
    {
        // in the path, which the log names
        var marker = Guid.NewGuid().ToString("N");

        // a response that never ends fails here, not at the client's usual timeout
        using var client = host.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);

        // Kestrel takes only ASCII in a header value, where IIS would send ASP.NET's UTF-8
        var response = await client.GetAsync($"/Respond.ashx/{marker}?{query}&body=done{(flush ? "&flush=1" : "")}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("done", await response.Content.ReadAsStringAsync());
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.False(response.Headers.TryGetValues(header, out _) || response.Content.Headers.TryGetValues(header, out _), $"{header} went out.");

        // logged by name, never by value, which may be a secret
        Assert.Contains(host.Log.Entries, entry => entry.StartsWith("Warning Alethic.AspNetCore.SystemWeb.Requests:", StringComparison.Ordinal) && entry.Contains(marker) && entry.Contains(header));
        Assert.DoesNotContain(host.Log.Entries, entry => entry.Contains("José") || entry.Contains("Résumé"));
    }

    [Fact]
    public async Task TabInAHeaderValueGoesOut()
    {
        var response = await RawHttp.GetAsync(host.Address, "/Respond.ashx?header=X-Tab&value=a%09b&body=done");

        Assert.Equal(200, response.Status);
        Assert.Equal("done", Encoding.UTF8.GetString(response.Body));
#if NET
        Assert.Equal("a\tb", response.Headers["X-Tab"]);
#else
        // Kestrel 2.3 refuses a tab; a field value reads a space the same
        Assert.Equal("a b", response.Headers["X-Tab"]);
#endif
    }

    [Fact]
    public async Task NulInAHeaderValueMakesNoHeaderOfItsOwn()
    {
        // ASP.NET leaves control characters in a header value only with header checking off, which it reads once for
        // the application: a site of its own
        await using var site = await SiteHost.StartAsync(configure: options =>
        {
            var file = Path.Combine(options.PhysicalPath, "web.config");
            var config = File.ReadAllText(file);
            Assert.Contains("<httpRuntime targetFramework=\"4.8\" />", config);
            File.WriteAllText(file, config.Replace("<httpRuntime targetFramework=\"4.8\" />", "<httpRuntime targetFramework=\"4.8\" enableHeaderChecking=\"false\" />"));
        });

        var response = await RawHttp.GetAsync(site.Address, "/Respond.ashx?header=X-Echo&value=a%00Set-Cookie%00session=attacker&body=done");

        // the value reaches Kestrel whole, which refuses it for its NULs as it would for a CR or LF
        Assert.Equal(200, response.Status);
        Assert.False(response.Headers.ContainsKey("Set-Cookie"), "The NULs made a header of their own.");
        Assert.False(response.Headers.ContainsKey("X-Echo"));
        Assert.Equal("done", Encoding.UTF8.GetString(response.Body));
    }

    [Fact]
    public async Task HeadToAPageThatFlushesGetsTheHeadAlone()
    {
        // at an early flush ASP.NET adds Transfer-Encoding whatever the method, and Kestrel refuses it on a HEAD response
        var response = await RawHttp.SendAsync(host.Address, "HEAD", "/Chunked.ashx?count=2&delay=0");

        Assert.Equal(200, response.Status);
        Assert.False(response.Headers.ContainsKey("Transfer-Encoding"));
        Assert.StartsWith("text/plain", response.Headers["Content-Type"]);
        Assert.Empty(response.Body);
    }

    [Fact]
    public async Task HeadToABufferedPageGetsItsLength()
    {
        var response = await RawHttp.SendAsync(host.Address, "HEAD", "/Echo.aspx");

        Assert.Equal(200, response.Status);
        Assert.True(int.Parse(response.Headers["Content-Length"], CultureInfo.InvariantCulture) > 0);
        Assert.Empty(response.Body);
    }

    [Theory]
    [InlineData(204, null)]
    [InlineData(205, "0")]
    [InlineData(304, null)]
    public async Task ResponseThatCannotHaveABodyGoesOutWithoutOne(int status, string? length)
    {
        // the page writes a body all the same, and ASP.NET reports its length but for a 304
        var response = await RawHttp.GetAsync(host.Address, $"/Respond.ashx?status={status}&body=x");

        Assert.Equal(status, response.Status);
        Assert.False(response.Headers.ContainsKey("Transfer-Encoding"));
        Assert.Equal(length, response.Headers.TryGetValue("Content-Length", out var value) ? value : null);
        Assert.Empty(response.Body);
    }

    [Fact]
    public async Task ResponseEndsAtItsContentLength()
    {
        // a client reads no further under IIS either, which sends the rest all the same; Kestrel refuses it
        var response = await RawHttp.GetAsync(host.Address, "/Respond.ashx/overrun?header=Content-Length&value=2&body=xyz");

        Assert.Equal(200, response.Status);
        Assert.Equal("xy", Encoding.UTF8.GetString(response.Body));
        Assert.Contains(host.Log.Entries, entry => entry.StartsWith("Warning Alethic.AspNetCore.SystemWeb.Requests:", StringComparison.Ordinal) && entry.Contains("/Respond.ashx/overrun"));
    }

    [Fact]
    public async Task FlushedOutputArrivesBeforeTheConnectionCloses()
    {
        // Write, Flush, Close: the close comes while the flush is still on its way. RawHttp reads ASP.NET's chunks to the
        // last, which ASP.NET leaves out after a close
        var response = await RawHttp.GetAsync(host.Address, "/Respond.ashx?body=flushed-marker&close=1");

        Assert.Equal(200, response.Status);
        Assert.Equal("chunked", response.Headers["Transfer-Encoding"]);
        Assert.Equal("flushed-marker", Encoding.UTF8.GetString(response.Body));
    }

    [Fact]
    public async Task CloseWithNothingFlushedDropsTheConnection()
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host.Address.Host, host.Address.Port);
        using var stream = client.GetStream();
        await SendAsync(stream, "/Respond.ashx?body=unsent&close=bare", keepAlive: false);

        // as under IIS: nothing has gone out to keep, and the empty 200 ASP.NET then ends with would pass for a whole response
        Assert.Equal("", await ReadAsync(stream, null));
    }

    [Fact]
    public async Task ConnectionIsInOrderAfterAClose()
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host.Address.Host, host.Address.Port);
        using var stream = client.GetStream();

        // without Connection: close, so what becomes of the connection is the server's choice
        await SendAsync(stream, "/Respond.ashx?body=first&close=1", keepAlive: true);
        var first = await ReadAsync(stream, "\r\n0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 ", first);
        Assert.EndsWith("\r\n\r\n5\r\nfirst\r\n0\r\n\r\n", first);

#if NET
        // Kestrel 10 closes it after the response, as the application asked
        Assert.Equal("", await ReadAsync(stream, null));
#else
        // Kestrel 2.3 cannot once the head has gone out, so it keeps the connection, and the next response on it is whole
        await SendAsync(stream, "/Respond.ashx?body=second", keepAlive: false);
        var second = await ReadAsync(stream, null);
        Assert.StartsWith("HTTP/1.1 200 ", second);
        Assert.EndsWith("\r\n\r\nsecond", second);
#endif
    }

    async Task SendAsync(Stream stream, string target, bool keepAlive)
    {
        var head = Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: {host.Address.Authority}\r\n{(keepAlive ? "" : "Connection: close\r\n")}\r\n");
        await stream.WriteAsync(head, 0, head.Length);
    }

    /// <summary>
    /// Reads until what has come ends with <paramref name="end"/>; with <c>null</c>, until the server closes or resets the
    /// connection, which also ends the read early.
    /// </summary>
    static async Task<string> ReadAsync(Stream stream, string? end)
    {
        var received = new StringBuilder();
        var buffer = new byte[4096];
        var deadline = Task.Delay(TimeSpan.FromSeconds(30));
        while (end == null || !received.ToString().EndsWith(end, StringComparison.Ordinal))
        {
            int count;
            try
            {
                // throws at once on .NET Framework if the connection was reset before the call
                var read = stream.ReadAsync(buffer, 0, buffer.Length);
                if (await Task.WhenAny(read, deadline) != read)
                    throw new TimeoutException($"Waited 30 seconds for {(end == null ? "the server to close the connection" : "the end of the response")}, after: {received}");

                count = await read;
            }
            catch (IOException)
            {
                break;
            }

            if (count == 0)
                break;

            received.Append(Encoding.ASCII.GetString(buffer, 0, count));
        }

        return received.ToString();
    }

    [Fact]
    public async Task RequestOverTheLengthLimitGetsItsErrorPage()
    {
        // over ASP.NET's default 4 MB and under Kestrel's 30 MB: ASP.NET refuses the body by its length, flushes its error
        // page and closes the connection, as it has not read the body. The host's log has the error, as ASP.NET's 500
        host.Log.Expect("Maximum request length exceeded");
        using var client = host.CreateClient();
        var response = await client.PostAsync("/Echo.aspx", new ByteArrayContent(new byte[5 * 1024 * 1024]));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("Maximum request length exceeded", await response.Content.ReadAsStringAsync());
    }

}
