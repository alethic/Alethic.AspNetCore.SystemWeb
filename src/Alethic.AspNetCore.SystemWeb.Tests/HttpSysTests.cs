using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What differs between HTTP.sys and Kestrel, for an application served by the one as the README has it, instead of by the
/// other. Signing in to it is in <see cref="SignInTests"/>.
/// </summary>
public sealed class HttpSysTests
{

    /// <summary>
    /// Serves the test site, with <paramref name="config"/> in its <c>system.web</c>.
    /// </summary>
    static Task<SiteHost> StartAsync(string config = "") => SiteHost.StartAsync((app, site) =>
    {
        if (config.Length > 0)
        {
            // a part of the application's own system.web, of which a location has one too
            const string Part = "<customErrors mode=\"Off\" />";
            var file = Path.Combine(site, "web.config");
            var text = File.ReadAllText(file);
            Assert.Contains(Part, text);
            File.WriteAllText(file, text.Replace(Part, Part + config));
        }

        app.MapSystemWeb("/", site);
    }, httpSys: options => options.EnableResponseCaching = false);

    [Theory]
    [InlineData("whole")]
    [InlineData("bufferless")]
    [InlineData("async")]
    public async Task BodiesArriveWhole(string how)
    {
        await using var host = await StartAsync();
        foreach (var length in new[] { 0, 1, 48 * 1024, 48 * 1024 + 1, 3_000_000 })
            foreach (var chunked in new[] { false, true })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/Upload.ashx?how=" + how) { Content = new StringContent(new string('x', length)) };
                request.Headers.TransferEncodingChunked = chunked;
                using var response = await host.Client.SendAsync(request);
                Assert.Equal((length, chunked, HttpStatusCode.OK, length.ToString()), (length, chunked, response.StatusCode, Lines.Get(await response.Content.ReadAsStringAsync(), "length")));
            }
    }

    [Theory]
    [InlineData("how=transmit")]
    [InlineData("how=transmit&then=delete")]
    [InlineData("how=memory")]
    [InlineData("how=memory&then=delete")]
    public async Task ResponsesArriveWhole(string query)
    {
        await using var host = await StartAsync();
        var content = string.Concat(Enumerable.Range(0, 300_000).Select(i => $"{i,9};"));
        File.WriteAllText(Path.Combine(host.SitePath, "App_Data", "large.txt"), content);

        Assert.Equal($"before{content}after", await host.Client.GetStringAsync("/Download.ashx?file=large.txt&" + query));
    }

    /// <summary>
    /// A body the application has read whole has nothing more to give. Reading on for its end would now and then come after
    /// the last of the answer had begun to go out, and the server would cut the answer short.
    /// </summary>
    [Fact]
    public async Task AnswersToBodiesReadWholeArriveWhole()
    {
        await using var host = await StartAsync();
        var body = new string('x', 100_000);

        // 8 pages at a time, each waiting for its client as it reads past the read-ahead
        using var minimum = PoolMinimum.ForPagesThatWaitForClients(8);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            for (var i = 0; i < 50; i++)
            {
                using var response = await host.Client.PostAsync("/Echo.aspx", new StringContent(body));
                Assert.Equal(body, Lines.Get(await response.Content.ReadAsStringAsync(), "body"));
            }
        }));
    }

    /// <summary>
    /// What the application leaves of the body HTTP.sys reads by itself only once the last of the answer has begun to go out:
    /// an answer in pieces, to a client that sends all of its body before it reads, gets there only as the host reads on.
    /// </summary>
    [Fact]
    public async Task LongAnswerReachesAClientThatSendsAllOfItsBodyFirst()
    {
        const int Length = 10_000_000;
        await using var host = await StartAsync();
        using var connection = await RawConnection.OpenAsync(host.Address, slow: true);
        await connection.SendAsync($"POST /Upload.ashx?how=none&length={Length} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\nContent-Length: 20000000\r\n\r\n");
        await connection.SendBodyAsync(20_000_000);
        var answer = await connection.ReadAsync(null);
        Assert.StartsWith("HTTP/1.1 200 ", answer);
        Assert.Equal(Length + 8, answer.Length - answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) - 4);
    }

    [Fact]
    public async Task FlushedOutputArrivesAsItIsFlushed()
    {
        await using var host = await StartAsync();
        var steps = $"/Stepped.ashx?token={Guid.NewGuid():N}";

        // the handler writes each next line only once this one has been read, as in RequestTests
        using var response = await host.Client.GetAsync(steps + "&count=3", HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        for (var i = 1; i <= 3; i++)
        {
            Assert.Equal($"chunk {i}", await reader.ReadLineAsync());
            if (i < 3)
                await host.Client.GetStringAsync(steps + "&release=1");
        }

        Assert.Null(await reader.ReadLineAsync());
    }

    /// <summary>
    /// By default HTTP.sys would keep every static file, as ASP.NET lets it, for a day, and never look at it again. ASP.NET's
    /// own output cache is off: it keeps the file's response too, until Windows tells it of the change, a moment after, and
    /// answers a request that comes first with that response, which can't be sent once the file is gone.
    /// </summary>
    [Fact]
    public async Task StaticFilesAreServedAsTheyAre()
    {
        await using var host = await StartAsync("<caching><outputCache enableOutputCache=\"false\" /></caching>");
        var file = Path.Combine(host.SitePath, "changing.txt");
        File.WriteAllText(file, "first");
        Assert.Equal("first", await host.Client.GetStringAsync("/changing.txt"));

        File.Delete(file);
        using var response = await host.Client.GetAsync("/changing.txt");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

}
