using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

#if NET
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
#else
using Microsoft.AspNetCore.Server.Kestrel.Transport.Abstractions.Internal;
using Microsoft.Extensions.DependencyInjection;
#endif

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// How a request's body reaches the application: the first part along with the request, the rest as the application reads it.
/// </summary>
public sealed class UploadTests : IClassFixture<SharedSiteFixture>
{

    /// <summary>
    /// How much goes along with the request unless the application's options say otherwise.
    /// </summary>
    const int ReadAhead = 48 * 1024;

    readonly SiteHost host;

    public UploadTests(SharedSiteFixture fixture)
    {
        host = fixture.Host;
    }

    static byte[] CreateBytes(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        return bytes;
    }

    static string Hash(byte[] bytes)
    {
        using var hash = SHA1.Create();
        return BitConverter.ToString(hash.ComputeHash(bytes));
    }

    /// <summary>
    /// What the site says became of the request with the given token, once that is as <paramref name="done"/> wants it.
    /// </summary>
    static async Task<string> WaitForOutcomeAsync(SiteHost host, string token, Func<string, bool> done)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var outcome = await GetOutcomeAsync(host, token);
            if (done(outcome))
                return outcome;

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), $"After 30 seconds the request's outcome was '{outcome}'.");
            await Task.Delay(20);
        }
    }

    static Task<string> GetOutcomeAsync(SiteHost host, string token) => host.Client.GetStringAsync("/Upload.ashx?outcome=" + token);

    static string Head(string target, string framing, bool close = true) => $"POST {target} HTTP/1.1\r\nHost: localhost\r\n{(close ? "Connection: close\r\n" : "")}{framing}\r\n\r\n";

    [Theory]
    [InlineData("whole")]
    [InlineData("buffered")]
    [InlineData("bufferless")]
    [InlineData("async")]
    [InlineData("unlimited")]
    public async Task BodyArrivesWhole(string how)
    {
        foreach (var length in new[] { 0, 1, ReadAhead - 1, ReadAhead, ReadAhead + 1, 3_000_000 })
            foreach (var chunked in new[] { false, true })
            {
                var body = CreateBytes(length);
                using var request = new HttpRequestMessage(HttpMethod.Post, "/Upload.ashx?how=" + how) { Content = new ByteArrayContent(body) };
                request.Headers.TransferEncodingChunked = chunked;
                using var response = await host.Client.SendAsync(request);
                var answer = await response.Content.ReadAsStringAsync();
                Assert.Equal((length, chunked, HttpStatusCode.OK, length.ToString(), Hash(body)), (length, chunked, response.StatusCode, Lines.Get(answer, "length"), Lines.Get(answer, "hash")));
            }
    }

    [Fact]
    public async Task UploadedFileArrivesWhole()
    {
        var file = CreateBytes(3_000_000);
        using var form = new MultipartFormDataContent() { { new ByteArrayContent(file), "file", "photo.jpg" } };
        using var response = await host.Client.PostAsync("/Upload.ashx?how=file", form);
        Assert.Equal(Hash(file), Lines.Get(await response.Content.ReadAsStringAsync(), "hash"));
    }

#if NET

    [Theory]
    [InlineData("whole")]
    [InlineData("async")]
    public async Task BodyOverHttp2ArrivesWhole(string how)
    {
        await using var host = await SiteHost.StartAsync(http2: true);
        foreach (var length in new[] { 0, 1, ReadAhead, 3_000_000 })
        {
            var body = CreateBytes(length);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/Upload.ashx?how=" + how) { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact, Content = new ByteArrayContent(body) };

            // no chunks there, and then no length either
            request.Content.Headers.ContentLength = null;
            request.Headers.TransferEncodingChunked = true;
            using var response = await host.Client.SendAsync(request);
            Assert.Equal((length, Hash(body)), (length, Lines.Get(await response.Content.ReadAsStringAsync(), "hash")));
        }
    }

    [Theory]
    [InlineData(null, null, 2 * 100 * 768 * 1024)]

    // which it doesn't make smaller, nor too large
    [InlineData(null, 1, 2 * 768 * 1024)]
    [InlineData(null, 10_000, int.MaxValue)]

    // the host's own choice
    [InlineData(500_000, null, 500_000)]
    public async Task ConnectionHasRoomForAllItsRequestsUnlessTheHostSaysOtherwise(int? window, int? streams, int expected)
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Run(context => context.Response.WriteAsync(context.RequestServices.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits.Http2.InitialConnectionWindowSize.ToString()));
        }, addServices: services => services.Configure<KestrelServerOptions>(options =>
        {
            options.Limits.Http2.InitialConnectionWindowSize = window ?? options.Limits.Http2.InitialConnectionWindowSize;
            options.Limits.Http2.MaxStreamsPerConnection = streams ?? options.Limits.Http2.MaxStreamsPerConnection;
        }));
        Assert.Equal(expected.ToString(), await host.Client.GetStringAsync("/"));
    }

    /// <summary>
    /// Kestrel's sockets may run what they read on the thread that read it, with the application on dedicated threads.
    /// </summary>
    [Theory]
    [InlineData("whole", 1)]
    [InlineData("async", 1)]
    [InlineData("whole", 60_000)]
    public async Task SocketsMayRunTheServersWorkOnTheThreadThatReadIt(string how, int firstPart)
    {
        await using var host = await SiteHost.StartAsync((app, site) => app.MapSystemWeb("/", site, options => options.Threads = SystemWebThreads.Dedicated),
            addServices: services => services.Configure<SocketTransportOptions>(options => options.UnsafePreferInlineScheduling = true));
        using var connection = await RawConnection.OpenAsync(host.Address);

        // where the request comes before the part of the body that goes along with it, and with it
        await connection.SendAsync(Head("/Upload.ashx?how=" + how, "Content-Length: 200000") + new string('x', firstPart));
        await Task.Delay(200);
        await connection.SendBodyAsync(200_000 - firstPart);
        Assert.Equal("200000", Lines.Get(await connection.ReadAsync(null), "length"));
    }

    /// <summary>
    /// But not with <see cref="SystemWebThreads.ThreadPool"/>, which would run pages on the threads that read their requests: a
    /// page that waits for more of its body would wait for the very thread it holds. Such a mapping fails, and starts nothing;
    /// and so does the first of a registered application.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplicationOnThePoolIsRefusedTheSocketsThreads(bool registered)
    {
        var log = new LogCapture();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var host = await SiteHost.StartAsync((app, site) =>
            {
                if (registered)
                    app.MapSystemWebApplication("/", "site");
                else
                    app.MapSystemWeb("/", site, options => options.Threads = SystemWebThreads.ThreadPool);
            }, log: log,
                register: registered ? (Action<IServiceCollection, string>)((services, site) => services.AddSystemWebApplication("site", "/", site, options => options.Threads = SystemWebThreads.ThreadPool)) : null,
                addServices: services => services.Configure<SocketTransportOptions>(options => options.UnsafePreferInlineScheduling = true));
        });

        Assert.Contains("UnsafePreferInlineScheduling on", error.Message);
        Assert.DoesNotContain(log.Entries, entry => entry.Contains(" runs its requests on "));
    }

#else

    [Theory]
    [InlineData("whole", 1)]
    [InlineData("async", 1)]
    [InlineData("whole", 60_000)]
    public async Task ServerMayRunTheApplicationOnItsOwnThread(string how, int firstPart)
    {
        await using var host = await SiteHost.StartAsync((app, site) => app.MapSystemWeb("/", site, options => options.Threads = SystemWebThreads.Dedicated),
            listen: options => options.KestrelServerOptions.ApplicationSchedulingMode = SchedulingMode.Inline);
        using var connection = await RawConnection.OpenAsync(host.Address);

        // where the request comes before the part of the body that goes along with it, and with it
        await connection.SendAsync(Head("/Upload.ashx?how=" + how, "Content-Length: 200000") + new string('x', firstPart));
        await Task.Delay(200);
        await connection.SendBodyAsync(200_000 - firstPart);
        Assert.Equal("200000", Lines.Get(await connection.ReadAsync(null), "length"));
    }

    /// <summary>
    /// But not with <see cref="SystemWebThreads.ThreadPool"/>, which would run pages on Kestrel's I/O threads: a page that
    /// waits for its client to take what it writes would wait for the very thread it holds. Such a mapping fails, and starts
    /// nothing; and so does the first of a registered application.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplicationOnThePoolIsRefusedKestrelsThreads(bool registered)
    {
        var log = new LogCapture();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var host = await SiteHost.StartAsync((app, site) =>
            {
                if (registered)
                    app.MapSystemWebApplication("/", "site");
                else
                    app.MapSystemWeb("/", site, options => options.Threads = SystemWebThreads.ThreadPool);
            }, log: log,
                listen: options => options.KestrelServerOptions.ApplicationSchedulingMode = SchedulingMode.Inline,
                register: registered ? (Action<IServiceCollection, string>)((services, site) => services.AddSystemWebApplication("site", "/", site, options => options.Threads = SystemWebThreads.ThreadPool)) : null);
        });

        Assert.Contains("ApplicationSchedulingMode is Inline", error.Message);
        Assert.DoesNotContain(log.Entries, entry => entry.Contains(" runs its requests on "));
    }

#endif

    [Theory]

    // where the request's Content-Length stays the compressed body's, and where more middleware, after that, has put its own
    // stream before the decompressed body on .NET 10, or has taken the length away on .NET Framework
    [InlineData(false)]
    [InlineData(true)]
    public async Task BodyThatTheHostDecompressesArrivesWhole(bool more)
    {
#if NET
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.UseRequestDecompression();
            app.Use((context, next) =>
            {
                if (more)
                    context.Request.EnableBuffering();

                return next();
            });
            app.MapSystemWeb("/", site);
        }, addServices: services => services.AddRequestDecompression());
        var isLengthKnownToBeWrong = true;
#else
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use((context, next) =>
            {
                if (context.Request.ContentLength > 0)
                    context.Request.Body = new GZipStream(context.Request.Body, CompressionMode.Decompress);
                if (more)
                    context.Request.ContentLength = null;

                return next();
            });
            app.MapSystemWeb("/", site);
        });
        var isLengthKnownToBeWrong = more;
#endif

        // the last as long compressed, so that this length goes on to ASP.NET if nothing says that it is another's
        var bodies = new[] { (Body: new byte[10_000], Length: "10000"), (Body: new byte[3_000_000], Length: "0") }.ToList();
        if (isLengthKnownToBeWrong)
            bodies.Add((CreateBytes(3_000_000), "0"));

        foreach (var how in new[] { "whole", "bufferless", "async" })
            foreach (var (body, length) in bodies)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/Upload.ashx?how=" + how) { Content = new ByteArrayContent(Compress(body)) };
                request.Content.Headers.ContentEncoding.Add("gzip");
                using var response = await host.Client.SendAsync(request);
                var answer = await response.Content.ReadAsStringAsync();
                Assert.Equal((how, HttpStatusCode.OK, body.Length.ToString(), Hash(body), length), (how, response.StatusCode, Lines.Get(answer, "length"), Lines.Get(answer, "hash"), Lines.Get(answer, "contentLength")));
            }
    }

    static byte[] Compress(byte[] bytes)
    {
        var result = new MemoryStream();
        using (var compressing = new GZipStream(result, CompressionMode.Compress))
            compressing.Write(bytes, 0, bytes.Length);

        return result.ToArray();
    }

    [Fact]
    public async Task ApplicationReadsTheBodyAsItIsSent()
    {
        await using var host = await SiteHost.StartAsync(configure: options => options.UploadReadAheadSize = 0);
        foreach (var how in new[] { "bufferless", "async" })
            foreach (var chunked in new[] { false, true })
            {
                using var connection = await RawConnection.OpenAsync(host.Address);
                await connection.SendAsync(Head($"/Upload.ashx?how={how}&size=5&echo=1", chunked ? "Transfer-Encoding: chunked" : "Content-Length: 15"));
                foreach (var part in new[] { "first", "2nd.." })
                {
                    // each goes only once the application has answered the last
                    await connection.SendAsync(chunked ? $"5\r\n{part}\r\n" : part);
                    Assert.EndsWith($"5\r\n{part}\r\n", await connection.ReadAsync($"5\r\n{part}\r\n"));
                }

                await connection.SendAsync(chunked ? "5\r\nthird\r\n0\r\n\r\n" : "third");
                Assert.Equal("5\r\nthird\r\n0\r\n\r\n", await connection.ReadAsync(null));
            }
    }

    [Theory]
    [InlineData(null, 20, 20)]
    [InlineData(null, ReadAhead, 100_000)]
    [InlineData(5_000_000, 3_000_000, 3_000_000)]
    public async Task ApplicationStartsOnceTheFirstPartIsThere(int? readAhead, int firstPart, int length)
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use((context, next) =>
            {
                // the server would answer a client this slow itself, if the site is slow to start
                context.Features.Get<IHttpMinRequestBodyDataRateFeature>()!.MinDataRate = null;
                return next();
            });
            app.MapSystemWeb("/", site, options => options.UploadReadAheadSize = readAhead ?? options.UploadReadAheadSize);
        });
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync(Head("/Upload.ashx?how=whole&token=a", "Content-Length: " + length) + new string('x', firstPart - 1));
        await Task.Delay(1000);
        Assert.Equal("", await GetOutcomeAsync(host, "a"));

        await connection.SendAsync("x");
        await WaitForOutcomeAsync(host, "a", outcome => outcome != "");
        await connection.SendAsync(new string('x', length - firstPart));
        Assert.StartsWith("HTTP/1.1 200 ", await connection.ReadAsync(null));
        Assert.Equal("read " + length, await GetOutcomeAsync(host, "a"));
    }

    [Theory]
    [InlineData("whole", false)]
    [InlineData("whole", true)]
    [InlineData("bufferless", false)]
    [InlineData("bufferless", true)]
    [InlineData("async", false)]
    [InlineData("async", true)]
    public async Task BodyCutOffIsNotTakenForAWholeOne(string how, bool reset)
    {
        var token = Guid.NewGuid().ToString("N");
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync(Head($"/Upload.ashx?how={how}&token={token}", "Content-Length: 200000") + new string('x', 100_000));
        await WaitForOutcomeAsync(host, token, outcome => outcome == "started");
        connection.Leave(reset);
        Assert.StartsWith("HttpException ", await WaitForOutcomeAsync(host, token, outcome => outcome != "started"));
    }

    [Fact]
    public async Task BodyCutOffInItsFirstPartNeverReachesTheApplication()
    {
        var token = Guid.NewGuid().ToString("N");
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync(Head($"/Upload.ashx?how=whole&token={token}", "Content-Length: 20") + "ten of it.");
        connection.Leave(reset: false);
        await Task.Delay(1000);
        Assert.Equal("", await GetOutcomeAsync(host, token));
    }

    [Theory]

    // which the server answers, and which ASP.NET
    [InlineData(10)]
    [InlineData(100_000)]
    public async Task MalformedBodyIsABadRequest(int length)
    {
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync(Head("/Upload.ashx?how=whole", "Transfer-Encoding: chunked") + $"{length:x}\r\n{new string('x', length)}\r\nno length\r\n");
        Assert.StartsWith("HTTP/1.1 400 ", await connection.ReadAsync(null));
    }

    [Theory]

    // Kestrel knows so from the first, and only as the application reads
    [InlineData(false)]
    [InlineData(true)]
    public async Task BodyOverTheServersLimitIsRefused(bool chunked)
    {
        const int Limit = 30_000_000;
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync(Head("/Upload.ashx?how=unlimited", chunked ? "Transfer-Encoding: chunked" : $"Content-Length: {Limit + 1}"));
        if (chunked)
            await connection.SendAsync($"{Limit + 1:x}\r\n{new string('x', Limit + 1)}");

        Assert.StartsWith("HTTP/1.1 413 ", await connection.ReadAsync(null));
    }

    [Fact]
    public async Task ApplicationThatLooksBeforeItReadsAnswersABodyOverTheServersLimitItself()
    {
        // the server's refusal, which comes as the rest is read, must not take the answer with it
        await using var host = await SiteHost.StartAsync(configure: options => options.UploadReadAheadSize = 0);
        for (var i = 0; i < 30; i++)
        {
            using var connection = await RawConnection.OpenAsync(host.Address);
            await connection.SendAsync(Head("/Upload.ashx?how=none", "Content-Length: 40000000", close: false));
            Assert.StartsWith("HTTP/1.1 200 ", await connection.ReadAsync("answered"));
        }
    }

    [Fact]
    public async Task PartToReadAheadIsNeverNegative()
    {
        Assert.Equal(ReadAhead, new SystemWebApplicationOptions().UploadReadAheadSize);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await using var host = await SiteHost.StartAsync(configure: options => options.UploadReadAheadSize = -1);
        });
    }

    [Fact]
    public async Task SlowBodyOverAspNetsLimitGetsItsErrorPageToo()
    {
        // which ASP.NET sends at once, and then closes the connection: the rest is read all the same, for longer than Kestrel
        // would, as a client that still sends when the connection goes never sees the page
        const int Length = 5 * 1024 * 1024;
        host.Log.Expect("Maximum request length exceeded");
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync(Head("/Upload.ashx?how=whole", "Content-Length: " + Length, close: false));
        for (var i = 0; i < 8; i++)
        {
            await connection.SendBodyAsync(Length / 8);
            await Task.Delay(1000);
        }

        var answer = await connection.ReadAsync("\r\n0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 500 ", answer);
        Assert.Contains("Maximum request length exceeded", answer);
        Assert.EndsWith("\r\n0\r\n\r\n", answer);
    }

    [Fact]
    public async Task BodyOverAspNetsLimitIsRefusedAsItIsRead()
    {
        // 4 MB, unless httpRuntime's maxRequestLength says otherwise; of a length nobody knows before. The host's log has the
        // error, as ASP.NET's 500
        host.Log.Expect("Maximum request length exceeded");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/Upload.ashx?how=whole") { Content = new ByteArrayContent(new byte[5 * 1024 * 1024]) };
        request.Headers.TransferEncodingChunked = true;
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("Maximum request length exceeded", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task BodyThatComesTooSlowlyForTheServerTimesOut()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use((context, next) =>
            {
                // on average, so that what comes at once counts for a while
                context.Features.Get<IHttpMinRequestBodyDataRateFeature>()!.MinDataRate = new MinDataRate(1_000_000, TimeSpan.FromSeconds(1.5));
                return next();
            });
            app.MapSystemWeb("/", site);
        });

        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync(Head("/Upload.ashx?how=whole", "Content-Length: 200000") + new string('x', 100_000));
        Assert.StartsWith("HTTP/1.1 408 ", await connection.ReadAsync(null));
    }

    [Fact]
    public async Task ApplicationThatAnswersWithoutReadingTheBodyKeepsItsConnection()
    {
        var token = Guid.NewGuid().ToString("N");
        using var connection = await RawConnection.OpenAsync(host.Address);
        for (var i = 0; i < 3; i++)
        {
            // the server reads the rest, and so finds the next request
            var sending = connection.SendAsync(Head("/Upload.ashx?how=none&token=" + token, "Content-Length: 3000000", close: false) + new string('x', 3_000_000));
            Assert.StartsWith("HTTP/1.1 200 ", await connection.ReadAsync("\r\n\r\nanswered"));
            await sending;
        }

        // but for the errors of the bodies over ASP.NET's limit that other tests send it
        Assert.DoesNotContain(host.Log.Entries, entry => entry.Contains("Upload.ashx") && !entry.Contains("Maximum request length exceeded") && (entry.StartsWith("Error", StringComparison.Ordinal) || entry.StartsWith("Warning", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("none", "HTTP/1.1 200 ", "answered")]
    [InlineData("nothing", "HTTP/1.1 204 ", "")]

    // while a read of its own still waits for the client
    [InlineData("abandoned&size=100000", "HTTP/1.1 200 ", "answered")]
    public async Task SoItDoesForAClientThatTakesLong(string how, string status, string body)
    {
        // the answer doesn't wait for the rest, nor the rest for Kestrel, which would close the connection after 5 seconds
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync(Head("/Upload.ashx?how=" + how, "Content-Length: 200000", close: false) + new string('x', 100_000));
        Assert.StartsWith(status, await connection.ReadAsync("\r\n\r\n" + body));
        await Task.Delay(TimeSpan.FromSeconds(7));
        await connection.SendAsync(new string('x', 100_000) + "GET /Upload.ashx?outcome=x HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 ", await connection.ReadAsync(null));
    }

    [Theory]

    // which waits to be told to send the body, and is, as the first part is read ahead
    [InlineData("Expect: 100-continue\r\n")]
    [InlineData("")]
    public async Task LongAnswerReachesAClientThatSendsAllOfItsBodyFirst(string expect)
    {
        // which would never end if the rest of the body had to wait for the answer to have gone
        const int Length = 10_000_000;
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync(Head($"/Upload.ashx?how=none&length={Length}", expect + "Content-Length: 20000000"));
        await connection.SendBodyAsync(20_000_000);
        var answer = await connection.ReadAsync(null);
        Assert.Contains("HTTP/1.1 200 ", answer);
        Assert.Equal(Length + 8, answer.Length - answer.LastIndexOf("\r\n\r\n", StringComparison.Ordinal) - 4);
    }

    [Theory]

    // ASP.NET chunks a 200, and leaves it to the server to frame any other
    [InlineData(200, "HTTP/1.1", "0\r\n\r\n")]
    [InlineData(403, "HTTP/1.1", "0\r\n\r\n")]

    // which has no chunks, so the response ends with the connection
    [InlineData(200, "HTTP/1.0", null)]
    public async Task AnswerEndsThoughTheClientHasNotSentTheRest(int status, string protocol, string? end)
    {
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync($"POST /Upload.ashx?how=flushed&status={status} {protocol}\r\nHost: localhost\r\nContent-Length: 200000\r\n\r\n{new string('x', 100_000)}");
        var answer = await connection.ReadAsync(end);
        Assert.StartsWith($"HTTP/1.1 {status} ", answer);
        Assert.Contains("answered", answer);
        Assert.Contains(" in parts", answer);
    }

    [Fact]
    public async Task AnswerThatMiddlewareHoldsBackDoesNotWaitForTheRest()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use(async (context, next) =>
            {
                var body = context.Response.Body;
                var held = new MemoryStream();
                context.Response.Body = held;
                await next();
                context.Response.Body = body;
                await body.WriteAsync(held.ToArray(), 0, (int)held.Length);
            });
            app.MapSystemWeb("/", site);
        });

        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync(Head("/Upload.ashx?how=none", "Content-Length: 200000") + new string('x', 100_000));
        Assert.EndsWith("\r\n\r\nanswered", await connection.ReadAsync("answered"));
    }

    [Fact]
    public async Task NorDoesOneThatItPassesOn()
    {
        // where the server is never told that the response is complete, only that the request is
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use((context, next) =>
            {
                context.Response.Body = new PassingStream(context.Response.Body);
                return next();
            });
            app.MapSystemWeb("/", site);
        });

        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync(Head("/Upload.ashx?how=flushed&status=403", "Content-Length: 200000", close: false) + new string('x', 100_000));
        Assert.Contains(" in parts\r\n0\r\n\r\n", await connection.ReadAsync("0\r\n\r\n"));
    }

    [Fact]
    public async Task ServerNeverAsksForTheBodyInTheMiddleOfTheAnswer()
    {
        // it does as the application reads, if the answer hasn't started, for a client that waits to be told to send the body
        await using var host = await SiteHost.StartAsync(configure: options => options.UploadReadAheadSize = 0);
        await host.Client.GetStringAsync("/Upload.ashx?outcome=x");

        // 8 pages at a time, each waiting for its client to send the body
        using var minimum = PoolMinimum.ForPagesThatWaitForClients(8);
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            var all = new List<string>();
            for (var i = 0; i < 100; i++)
            {
                using var connection = await RawConnection.OpenAsync(host.Address);
                await connection.SendAsync(Head("/Upload.ashx?how=bufferless&begin=1", "Expect: 100-continue\r\nContent-Length: 10"));
                var answer = await connection.ReadSomeAsync();
                await connection.SendAsync("0123456789");
                all.Add(answer + await connection.ReadAsync(null));
            }

            return all;
        }));
        Assert.All(answers.SelectMany(all => all), answer =>
        {
            Assert.True(answer.LastIndexOf("HTTP/1.1 100 ", StringComparison.Ordinal) <= 0, answer);
            Assert.Contains("length: 10\n", answer);
        });
    }

    [Fact]
    public async Task ReadTheApplicationHasAbandonedEndsWithTheRequest()
    {
        const string Ended = "InvalidOperationException: The request has ended.";

        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync(Head("/Upload.ashx?how=abandoned&size=100000&token=left", "Content-Length: 200000") + new string('x', 100_000));
        await connection.ReadAsync("answered");
        Assert.Equal(Ended, await WaitForOutcomeAsync(host, "left", outcome => outcome != "started"));

        // and so does one it begins after that, which must not get anything of another request's
        Assert.Equal(Ended, await host.Client.GetStringAsync("/Upload.ashx?late=left"));
    }

    [Fact]
    public async Task ApplicationMayGiveUpOnAClientAsItReads()
    {
        // which is no error of the host's, though a cache of its must not take it for an answer
        var outcomes = new ConcurrentQueue<object>();
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use(async (context, next) =>
            {
                try
                {
                    await next();
                    if (context.Request.Method == "POST")
                        outcomes.Enqueue(context.Response.StatusCode);
                }
                catch (Exception e)
                {
                    outcomes.Enqueue(e);
                    throw;
                }
            });
            app.MapSystemWeb("/", site);
        });

        // each of the 50 pages waits for its client as it reads past the read-ahead, however fast that has sent the rest
        using var minimum = PoolMinimum.ForPagesThatWaitForClients(50);
        await Task.WhenAll(Enumerable.Range(0, 50).Select(async i =>
        {
            using var connection = await RawConnection.OpenAsync(host.Address);
            await connection.SendAsync(Head($"/Upload.ashx?how=abandoned&size=100000&close=1&token={i}", "Content-Length: 200000") + new string('x', 100_000));
            Assert.Equal("", await connection.ReadAsync(null));
        }));
        await WaitForOutcomeAsync(host, "0", outcome => outcome != "started");
        Assert.Equal(new object[] { 499 }, outcomes.Distinct());
    }

#if NET

    [Fact]
    public async Task BodyBehindMiddlewaresStreamComesInBlocksToo()
    {
        // not in the 4 KB at a time that ASP.NET Core's reader makes of it
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use((context, next) =>
            {
                context.Request.EnableBuffering();
                return next();
            });
            app.MapSystemWeb("/", site);
        });

        using var connection = await RawConnection.OpenAsync(host.Address);
        var sending = connection.SendAsync(Head("/Upload.ashx?how=async&size=65536&echo=1", "Content-Length: 3000000") + new string('x', 3_000_000));
        var answer = await connection.ReadAsync(null);
        await sending;

        // as ASP.NET's chunks show, one for each read
        var chunks = answer.Substring(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 2).Split(["\r\n"], StringSplitOptions.RemoveEmptyEntries).Count(line => line[0] == 'x');
        Assert.InRange(chunks, 1, 300);
    }

#endif

    [Fact]
    public async Task HostThatStopsDoesNotWaitForTheRest()
    {
        var host = await SiteHost.StartAsync(shutdownTimeout: TimeSpan.FromSeconds(30));
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync(Head("/Upload.ashx?how=none", "Content-Length: 200000", close: false) + new string('x', 100_000));
        await connection.ReadAsync("\r\n\r\nanswered");

        // but for 5 seconds, rather than for as long as the host lets its requests take
        var stopwatch = Stopwatch.StartNew();
        await host.DisposeAsync();
        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(15));
    }

}
