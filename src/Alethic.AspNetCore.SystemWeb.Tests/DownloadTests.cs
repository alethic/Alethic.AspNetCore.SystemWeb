using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

#if NET
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.Extensions.DependencyInjection;
#else
using Microsoft.AspNetCore.Connections;
#endif

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// How a large response reaches the client: no faster than the client takes it, and with its files read as they go.
/// </summary>
public sealed class DownloadTests : IClassFixture<SharedSiteFixture>
{

    readonly SiteHost host;

    public DownloadTests(SharedSiteFixture fixture)
    {
        host = fixture.Host;
    }

    static byte[] CreateFile(SiteHost host, string name, int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(host.SitePath, name), bytes);
        return bytes;
    }

    [Theory]
    [InlineData("transmit", false)]
    [InlineData("transmit", true)]
    [InlineData("write", false)]
    [InlineData("write", true)]
    [InlineData("memory", false)]
    [InlineData("handle", true)]
    public async Task FileArrivesWholeAndInItsPlace(string how, bool part)
    {
        // of which some go to the server at once, and some a piece at a time
        foreach (var size in new[] { 10, 64 * 1024, 64 * 1024 + 1, 3_000_000 })
        {
            var name = $"{how}{part}{size}.bin";
            var file = CreateFile(host, "App_Data/" + name, size);
            var (offset, length) = part ? (size / 3, size / 2) : (0, size);
            var query = $"file={name}&how={how}" + (part ? $"&offset={offset}&length={length}" : "");
            using var response = await host.Client.GetAsync("/Download.ashx?" + query);
            var body = await response.Content.ReadAsByteArrayAsync();
            var expected = Encoding.ASCII.GetBytes("before").Concat(file.Skip(offset).Take(length)).Concat(Encoding.ASCII.GetBytes("after"));
            Assert.Equal((size, expected.Count()), (size, body.Length));
            Assert.Equal(body.Length, response.Content.Headers.ContentLength);
            Assert.True(expected.SequenceEqual(body), $"{size} bytes: not those sent.");
        }
    }

    [Fact]
    public async Task LargeStaticFileIsServedInPartsToo()
    {
        var file = CreateFile(host, "large.bin", 3_000_000);
        Assert.True(file.SequenceEqual(await host.Client.GetByteArrayAsync("/large.bin")));

        using var request = new HttpRequestMessage(HttpMethod.Get, "/large.bin");
        request.Headers.Range = new RangeHeaderValue(1_000_000, 1_999_999);
        using var part = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.True(file.Skip(1_000_000).Take(1_000_000).SequenceEqual(await part.Content.ReadAsByteArrayAsync()));

        using var head = await host.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/large.bin"));
        Assert.Equal(file.Length, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
    }

    [Theory(Timeout = 60_000)]
    [InlineData("overwrite")]
    [InlineData("delete")]
    public async Task FileMayGoOnceItsFlushReturns(string then)
    {
        var name = then + ".bin";
        var file = CreateFile(host, "App_Data/" + name, 30_000_000);
        using var response = await host.Client.GetAsync($"/Download.ashx?file={name}&how=transmit&then={then}", HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);

        // time for the application to go on, if it doesn't wait for the rest of the file to be read
        await Task.Delay(500, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(6 + file.Length + 5, body.Length);
        Assert.True(file.SequenceEqual(body.Skip(6).Take(file.Length)));
    }

    /// <summary>
    /// Asks for a file of 30 MB, and returns once the response has begun: the request has ended by then, and most of the file
    /// is still to be read.
    /// </summary>
    async Task<RawConnection> BeginDownloadAsync(string name)
    {
        var connection = await RawConnection.OpenAsync(host.Address, slow: true);
        await connection.SendAsync($"GET /Download.ashx/{name}?file={name}&how=transmit HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        Assert.Contains("\r\nContent-Length: 30000011\r\n", await connection.ReadSomeAsync());
        return connection;
    }

    [Fact]
    public async Task FileOnItsWayIsNotRewrittenButMayBeReplaced()
    {
        // or the client would get the beginning of one and the end of the other, of the right length
        CreateFile(host, "App_Data/current.bin", 30_000_000);
        var path = Path.Combine(host.SitePath, "App_Data", "current.bin");
        File.WriteAllText(path + ".next", "next");
        using var connection = await BeginDownloadAsync("current.bin");

        Assert.Throws<IOException>(() => File.WriteAllText(path, "next"));
        File.Replace(path + ".next", path, null);
        Assert.Equal("next", File.ReadAllText(path));
        var rest = await connection.ReadAsync(null);
        Assert.EndsWith("after", rest);
        Assert.InRange(rest.Length, 20_000_000, 30_000_011);
    }

    [Fact]
    public async Task FileThatCannotBeReadToItsEndIsNotTakenForAWholeOne()
    {
        const string Failed = "/Download.ashx/locked.bin failed after ";
        host.Log.Expect(Failed);
        CreateFile(host, "App_Data/locked.bin", 30_000_000);
        using var connection = await BeginDownloadAsync("locked.bin");
        string rest;
        using (var file = new FileStream(Path.Combine(host.SitePath, "App_Data", "locked.bin"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
#pragma warning disable CA1416 // not on macOS, where the library isn't either
            file.Lock(29_000_000, 1_000_000);
#pragma warning restore CA1416
            rest = await connection.ReadAsync(null);
        }

        Assert.InRange(rest.Length, 1, 29_000_000);
        Assert.Contains(host.Log.Entries, entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains(Failed) && entry.Contains(" bytes of its body had gone out;"));
    }

    /// <summary>
    /// ASP.NET keeps it to itself if its last flush failed, and ends the request as if it had sent the response. After another
    /// it goes on, with the length of what was to come already said: a client would take the next bytes for that, be they of the
    /// next response, or wait for them.
    /// </summary>
    [Theory]
    [InlineData("lose", false)]
    [InlineData("lose", true)]
    [InlineData("loseandflush", false)]
    [InlineData("loseandflush", true)]
    [InlineData("loseandgoon", false)]
    [InlineData("loseandgoon", true)]
    public async Task ResponseThatMissesAFileIsNotTakenForAWholeOne(string then, bool begun)
    {
        const string NotWhole = " to /Download.ashx is not whole";
        host.Log.Expect(NotWhole);
        var name = $"{then}-{begun}.bin";
        CreateFile(host, "App_Data/" + name, 100_000);
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync($"GET /Download.ashx?file={name}&how=transmit&then={then}&begun={(begun ? 1 : 0)} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        if (begun)
        {
            Assert.StartsWith("HTTP/1.1 200 ", await connection.ReadAsync("\r\n\r\n6\r\nbefore\r\n"));
            File.WriteAllText(Path.Combine(host.SitePath, "App_Data", name + ".go"), "");
            Assert.Equal("", await connection.ReadAsync(null));
        }
        else
        {
            var response = await connection.ReadAsync(null);
            Assert.StartsWith("HTTP/1.1 500 ", response);
            Assert.DoesNotContain("before", response);
        }

        Assert.Contains(LogCapture.EntriesFor(host.Log.AppId), entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains(NotWhole) && entry.Contains(name));
    }

    /// <summary>
    /// Serves the test site to clients that may take as long as they like to read what they asked for.
    /// </summary>
    static Task<SiteHost> StartPatientlyAsync() => SiteHost.StartAsync((app, site) =>
    {
        app.Use((context, next) =>
        {
            context.Features.Get<IHttpMinResponseDataRateFeature>()!.MinDataRate = null;
            return next();
        });
        app.MapSystemWeb("/", site);
    });

    static Task<string> GetOutcomeAsync(SiteHost host, string token) => host.Client.GetStringAsync("/Flood.ashx?outcome=" + token);

    [Theory]
    [InlineData("sync")]
    [InlineData("async")]
    public async Task FlushWaitsForASlowClient(string how)
    {
        const int Count = 500;
        await using var host = await StartPatientlyAsync();
        using var connection = await RawConnection.OpenAsync(host.Address, slow: true);
        await connection.SendAsync($"GET /Flood.ashx?how={how}&count={Count}&token=a HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

        // until something has gone, and then no more for a second
        var flushed = "";
        var since = Stopwatch.StartNew();
        for (var stopwatch = Stopwatch.StartNew(); flushed == "" || stopwatch.Elapsed < TimeSpan.FromSeconds(1); await Task.Delay(50))
        {
            Assert.True(since.Elapsed < TimeSpan.FromSeconds(60), $"After 60 seconds '{flushed}' had been flushed, and it still went on.");
            var now = await GetOutcomeAsync(host, "a");
            if (now != flushed)
                stopwatch.Restart();

            flushed = now;
        }

        Assert.InRange(int.Parse(flushed, CultureInfo.InvariantCulture), 1, Count / 2);

        // and once the client reads, it gets all of it
        var response = await connection.ReadAsync(null);
        Assert.EndsWith("xxx\r\n0\r\n\r\n", response);
        Assert.Equal(Count * 64 * 1024, response.Substring(response.IndexOf("\r\n\r\n", StringComparison.Ordinal)).Count(c => c == 'x'));
        Assert.Equal(Count.ToString(CultureInfo.InvariantCulture), await GetOutcomeAsync(host, "a"));
    }

    [Theory]
    [InlineData("sync", false)]
    [InlineData("sync", true)]
    [InlineData("async", false)]
    [InlineData("async", true)]
    public async Task FlushFailsOnceTheClientHasGone(string how, bool reset)
    {
        var token = Guid.NewGuid().ToString("N");
        using var connection = await RawConnection.OpenAsync(host.Address, slow: true);
        await connection.SendAsync($"GET /Flood.ashx?how={how}&count=100000&token={token} HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 ", await connection.ReadSomeAsync());
        connection.Leave(reset);

        // as under IIS, so an application that sends for as long as there is someone to send to knows when to stop
        Assert.Equal("ended by 0x800704CD", await WaitForEndAsync(host, token));
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("async")]
    public async Task SoDoesTheVeryFlushThatWaitedForIt(string how)
    {
        // and not just the next, which an application that sends one file never makes
        var token = Guid.NewGuid().ToString("N");
        CreateFile(host, $"App_Data/{token}.bin", 30_000_000);
        using var connection = await RawConnection.OpenAsync(host.Address, slow: true);
        await connection.SendAsync($"GET /Flood.ashx?how={how}&file={token}.bin&count=1&token={token} HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 ", await connection.ReadSomeAsync());
        await Task.Delay(200);
        Assert.Equal("", await GetOutcomeAsync(host, token));
        connection.Leave(reset: true);
        Assert.Equal("ended by 0x800704CD", await WaitForOutcomeAsync(host, token));
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("async")]
    public async Task SoDoesItBeforeTheServerCancelsItsTokens(string how)
    {
        // Kestrel takes no more of the response at once, but cancels its tokens only later, on the thread pool: when that is
        // busy, after ASP.NET has asked. Here, not before the test ends
        using var late = new CancellationTokenSource();
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use((context, next) =>
            {
                if (context.Request.Query.ContainsKey("file"))
                {
                    var server = context.Features.Get<IConnectionLifetimeFeature>()!;
                    context.Features.Set<IConnectionLifetimeFeature>(new LateConnection(server, late.Token));
                    context.RequestAborted = late.Token;
                }

                return next();
            });
            app.MapSystemWeb("/", site);
        });

        var token = Guid.NewGuid().ToString("N");
        CreateFile(host, $"App_Data/{token}.bin", 30_000_000);
        using var connection = await RawConnection.OpenAsync(host.Address, slow: true);
        await connection.SendAsync($"GET /Flood.ashx?how={how}&file={token}.bin&count=1&token={token} HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 ", await connection.ReadSomeAsync());
        await Task.Delay(200);
        Assert.Equal("", await GetOutcomeAsync(host, token));
        connection.Leave(reset: true);
        Assert.Equal("ended by 0x800704CD", await WaitForOutcomeAsync(host, token));
    }

#if !NET

    [Theory]
    [InlineData("sync")]
    [InlineData("async")]
    public async Task SoDoesItBeforeTheServerHearsOfIt(string how)
    {
        // Kestrel 2.3's transport lets a write that waits for room go on as it shuts the connection, and drops those after it;
        // its HTTP layer hears of that only in callbacks, on the thread pool, and the tokens are cancelled later still. A pipe
        // runs the callbacks registered on it in turn, in one work item: here one registered before Kestrel's holds them back
        // until the test ends, as a busy thread pool may for a moment. The tokens wait too
        using var gate = new ManualResetEventSlim();
        using var heard = new CountdownEvent(2);
        using var late = new CancellationTokenSource();
        var marked = false;
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use((context, next) =>
            {
                if (context.Request.Query.ContainsKey("file"))
                {
                    // the one connection whose callbacks wait
                    context.Features.Get<IConnectionItemsFeature>()!.Items[gate] = null;
                    Volatile.Write(ref marked, true);
                    var server = context.Features.Get<IConnectionLifetimeFeature>()!;
                    context.Features.Set<IConnectionLifetimeFeature>(new LateConnection(server, late.Token));
                    context.RequestAborted = late.Token;
                }

                return next();
            });
            app.MapSystemWeb("/", site);
        }, listen: options => options.Use(next => accepted =>
        {
#pragma warning disable CS0618 // as Kestrel 2.3 registers its own
            accepted.Transport.Output.OnReaderCompleted(Hold, accepted);
            accepted.Transport.Input.OnWriterCompleted(Hold, accepted);

            // which registers Kestrel's before it first waits: these run after them
            var serving = next(accepted);
            accepted.Transport.Output.OnReaderCompleted(OnHeard, accepted);
            accepted.Transport.Input.OnWriterCompleted(OnHeard, accepted);
#pragma warning restore CS0618
            return serving;
        }));

        try
        {
            var token = Guid.NewGuid().ToString("N");
            CreateFile(host, $"App_Data/{token}.bin", 30_000_000);
            using var connection = await RawConnection.OpenAsync(host.Address, slow: true);
            await connection.SendAsync($"GET /Flood.ashx?how={how}&file={token}.bin&count=1&token={token} HTTP/1.1\r\nHost: localhost\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 200 ", await connection.ReadSomeAsync());
            await Task.Delay(200);
            Assert.Equal("", await GetOutcomeAsync(host, token));
            connection.Leave(reset: true);
            Assert.Equal("ended by 0x800704CD", await WaitForOutcomeAsync(host, token));
        }
        finally
        {
            // before the host goes, so that Kestrel's callbacks have run by then
            gate.Set();
            if (Volatile.Read(ref marked))
                heard.Wait(TimeSpan.FromSeconds(30));
        }

        // what a pipe's completion callback throws ends the process, on the thread pool
        void Hold(Exception? _, object? state)
        {
            try
            {
                if (((ConnectionContext)state!).Items.ContainsKey(gate))
                    gate.Wait(TimeSpan.FromSeconds(60));
            }
            catch
            {

            }
        }

        void OnHeard(Exception? _, object? state)
        {
            try
            {
                if (((ConnectionContext)state!).Items.ContainsKey(gate))
                    heard.Signal();
            }
            catch
            {

            }
        }
    }

#endif

    /// <summary>
    /// A handler that sends a file while it impersonates someone who may read none, and says what came of it.
    /// </summary>
    const string Impersonating = """
        <%@ WebHandler Language="C#" Class="Impersonating" %>
        using System;
        using System.IO;
        using System.Runtime.InteropServices;
        using System.Web;

        public class Impersonating : IHttpHandler
        {
            [DllImport("kernel32.dll")]
            static extern IntPtr GetCurrentThread();

            [DllImport("advapi32.dll")]
            static extern bool ImpersonateAnonymousToken(IntPtr thread);

            [DllImport("advapi32.dll")]
            static extern bool RevertToSelf();

            public bool IsReusable { get { return false; } }

            public void ProcessRequest(HttpContext c)
            {
                string path = c.Server.MapPath("~/App_Data/" + c.Request.QueryString["file"]), outcome = "not impersonated";
                c.Response.TransmitFile(path);
                if (ImpersonateAnonymousToken(GetCurrentThread()))
                {
                    try
                    {
                        c.Response.Flush();
                        outcome = "sent";
                    }
                    catch (Exception e)
                    {
                        outcome = e.GetType().Name;
                    }
                    finally
                    {
                        RevertToSelf();
                    }
                }

                File.WriteAllText(path + ".outcome", outcome);
            }
        }
        """;

    [Theory]

    // read here, and by the host
    [InlineData(1_000)]
    [InlineData(200_000)]
    public async Task FileIsReadAsWhomTheApplicationImpersonates(int length)
    {
        host.Log.Expect($" to /Impersonating{length}.ashx is not whole, as part of it could not be sent. System.UnauthorizedAccessException");
        File.WriteAllText(Path.Combine(host.SitePath, $"Impersonating{length}.ashx"), Impersonating);
        CreateFile(host, $"App_Data/secret{length}.bin", length);
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync($"GET /Impersonating{length}.ashx?file=secret{length}.bin HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        Assert.DoesNotContain("HTTP/1.1 200 ", await connection.ReadAsync(null));
        Assert.Equal("UnauthorizedAccessException", File.ReadAllText(Path.Combine(host.SitePath, "App_Data", $"secret{length}.bin.outcome")));
    }

    static async Task<string> WaitForEndAsync(SiteHost host, string token)
    {
        var outcome = "";
        for (var stopwatch = Stopwatch.StartNew(); !outcome.StartsWith("ended", StringComparison.Ordinal); await Task.Delay(20))
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), $"After 30 seconds the request's outcome was '{outcome}'.");
            outcome = await GetOutcomeAsync(host, token);
        }

        return outcome;
    }

    /// <summary>
    /// The first outcome of a request that flushes once, which is also its last: a flush that has gone on shows at once.
    /// </summary>
    static async Task<string> WaitForOutcomeAsync(SiteHost host, string token)
    {
        var outcome = "";
        for (var stopwatch = Stopwatch.StartNew(); outcome == ""; await Task.Delay(20))
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), "After 30 seconds the request had no outcome.");
            outcome = await GetOutcomeAsync(host, token);
        }

        return outcome;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientCanBeSeenToHaveGoneAfterAWholeAnswerToo(bool reset)
    {
        // once the last of it is written, Kestrel itself says no more of the client
        var token = Guid.NewGuid().ToString("N");
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync($"GET /Flood.ashx?how=watch&token={token} HTTP/1.1\r\nHost: localhost\r\n\r\n");
        await connection.ReadAsync("\r\n\r\nanswered");
        connection.Leave(reset);
        Assert.Equal("ended as the client has gone", await WaitForEndAsync(host, token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlushThatWaitedGoesOnThoughItsClientHasLeftWithTheWholeResponse(bool httpSys)
    {
        // as a client may once it has that: here the last write of the response, which the flush waits for, returns only once the
        // server has seen the client go, as it may on a busy machine
        const int Length = 1_000_000;
        var seenToGo = new ConcurrentQueue<bool>();
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use((context, next) =>
            {
                if (context.Request.Query.ContainsKey("file"))
                {
                    var gone = context.Features.Get<IConnectionLifetimeFeature>()?.ConnectionClosed ?? context.RequestAborted;
                    var left = Length;
                    context.Response.Body = new PassingStream(context.Response.Body, async count =>
                    {
                        left -= count;
                        if (left == 0)
                        {
                            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(30), gone));
                            seenToGo.Enqueue(gone.IsCancellationRequested);
                        }
                    });
                }

                return next();
            });
            app.MapSystemWeb("/", site);
        }, httpSys: httpSys ? options => options.EnableResponseCaching = false : null);

        foreach (var how in new[] { "sync", "async" })
        {
            var token = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(host.SitePath, "App_Data", token + ".bin"), new string('x', Length - 1) + "!");
            Assert.Equal("", await GetOutcomeAsync(host, token));

            using var connection = await RawConnection.OpenAsync(host.Address);
            await connection.SendAsync($"GET /Flood.ashx?how={how}&file={token}.bin&count=1&length={Length}&token={token} HTTP/1.1\r\nHost: localhost\r\n\r\n");
            Assert.EndsWith("x!", await connection.ReadAsync("!"));
            connection.Leave(reset: false);
            Assert.Equal((how, "1"), (how, await WaitForOutcomeAsync(host, token)));
        }

        Assert.Equal([true, true], seenToGo);
    }

    [Fact]
    public async Task RequestTheHostGivesUpEndsAsIfTheClientHadGone()
    {
        // which middleware tells by a token of its own, as ASP.NET Core's request timeouts do
        using var giveUp = new CancellationTokenSource();
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use((context, next) =>
            {
                if (context.Request.Query.ContainsKey("count"))
                    context.RequestAborted = giveUp.Token;

                return next();
            });
            app.MapSystemWeb("/", site);
        });

        using var connection = await RawConnection.OpenAsync(host.Address, slow: true);
        await connection.SendAsync("GET /Flood.ashx?count=500&token=a HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 ", await connection.ReadSomeAsync());
        giveUp.Cancel();

        // and the client doesn't take what it has got for the whole
        Assert.DoesNotContain("\r\n0\r\n\r\n", await connection.ReadAsync(null));
        Assert.Equal("ended by 0x800704CD", await WaitForEndAsync(host, "a"));
    }

#if NET

    [Fact]
    public async Task RequestThatTakesTooLongForTheHostIsAnsweredByIt()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.UseRequestTimeouts();
            app.Use((context, next) =>
            {
                // the first would, as ASP.NET compiles the page
                if (!context.Request.Query.ContainsKey("wait"))
                    context.Features.GetRequiredFeature<IHttpRequestTimeoutFeature>().DisableTimeout();

                return next();
            });
            app.MapSystemWeb("/", site);
        }, addServices: services => services.AddRequestTimeouts(options => options.DefaultPolicy = new RequestTimeoutPolicy() { Timeout = TimeSpan.FromMilliseconds(500) }));

        await host.Client.GetStringAsync("/Thread.ashx");
        using var pages = new WaitingPages();
        var response = host.Client.GetAsync(pages.Url);
        await Task.Delay(1500);
        await pages.GoAsync(response);
        Assert.Equal(HttpStatusCode.GatewayTimeout, (await response).StatusCode);
    }

    [Fact]
    public async Task ClientThatLeavesLeavesNoHalfResponseInACache()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.UseResponseCaching();
            app.MapSystemWeb("/", site);
        }, addServices: services => services.AddResponseCaching());

        const string Request = "GET /Flood.ashx?count=100&token=a&cache=1 HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n";
        using (var connection = await RawConnection.OpenAsync(host.Address, slow: true))
        {
            await connection.SendAsync(Request);
            Assert.StartsWith("HTTP/1.1 200 ", await connection.ReadSomeAsync());
            connection.Leave(reset: true);
        }

        Assert.Equal("ended by 0x800704CD", await WaitForEndAsync(host, "a"));
        using (var connection = await RawConnection.OpenAsync(host.Address))
        {
            await connection.SendAsync(Request);
            var response = await connection.ReadAsync(null);
            Assert.Equal(100 * 64 * 1024, response.Substring(response.IndexOf("\r\n\r\n", StringComparison.Ordinal)).Count(c => c == 'x'));
        }
    }

#endif

    /// <summary>
    /// A connection that is said to have closed only once the given token is cancelled.
    /// </summary>
    sealed class LateConnection(IConnectionLifetimeFeature connection, CancellationToken closed) : IConnectionLifetimeFeature
    {

        public CancellationToken ConnectionClosed { get => closed; set => throw new NotSupportedException(); }

        public void Abort() => connection.Abort();

    }

}
