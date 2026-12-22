using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

#if !NET
using System.Globalization;
using System.Reflection;

using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http;
#endif

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// How a request's body is read for ASP.NET, from a stream that has no more than the test has given it.
/// </summary>
public sealed class RequestBodyTests : IDisposable
{

    readonly ManualResetEvent ready = new ManualResetEvent(false);
    readonly CountedFeatures features = new CountedFeatures();
    readonly Connection connection = new Connection();
    readonly LogCapture log = new LogCapture();

    public void Dispose() => ready.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BodyIsReadAheadOnlySoFar(bool serversOwn)
    {
        var sent = new Sent("one ", "two ", "three");
        var body = await StartAsync(sent, 6, serversOwn: serversOwn);

        Assert.Equal(6, body.AheadLength);
        Assert.False(body.IsAllAhead);
        Assert.Equal(-1, body.Length);
        Assert.Equal("one tw", TakeAhead(body));

        // the rest, as much at a time as there is room for and has come
        Assert.Equal("o ", await ReadAsync(body, 100));
        Assert.Equal("th", await ReadAsync(body, 2));
        Assert.Equal("ree", await ReadAsync(body, 100));
        sent.End();
        Assert.Equal("", await ReadAsync(body, 100));
        Assert.Equal("", await ReadAsync(body, 100));
        await body.EndAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShortBodyIsAllAhead(bool serversOwn)
    {
        var sent = new Sent("one ", "two");
        sent.End();
        var body = await StartAsync(sent, 100, serversOwn: serversOwn);

        Assert.True(body.IsAllAhead);
        Assert.Equal(7, body.Length);
        Assert.Equal("one two", TakeAhead(body));
        Assert.Equal("", await ReadAsync(body, 100));
        await body.EndAsync();
    }

    [Theory]
    [InlineData(7)]
    [InlineData(5)]
    [InlineData(9)]
    public async Task BodyEndsWhereItSaysItself(long contentLength)
    {
        // and not where the Content-Length does, which may be the length of another: the body as the client compressed it, say,
        // when middleware decompresses it
        var sent = new Sent("one ", "two");
        sent.End();
        var body = await StartAsync(sent, 100, contentLength);

        Assert.True(body.IsAllAhead);
        Assert.Equal(7, body.Length);
        Assert.Equal("one two", TakeAhead(body));
        await body.EndAsync();
    }

    [Fact]
    public async Task LengthThatProvesWrongIsNotPassedOn()
    {
        var sent = new Sent("one ", "two");
        var body = await StartAsync(sent, 5, contentLength: 4);

        Assert.False(body.IsAllAhead);
        Assert.Equal(-1, body.Length);
        Assert.Equal("one t", TakeAhead(body));
        Assert.Equal("wo", await ReadAsync(body, 100));
        await body.EndAsync();
    }

    [Fact]
    public async Task LongBodyIsReadAheadAsItComes()
    {
        // in an array that grows with it
        var text = string.Concat(Enumerable.Range(0, 30_000).Select(i => (char)('a' + i % 26)));
        var sent = new Sent(Enumerable.Range(0, 30).Select(i => text.Substring(i * 1000, 1000)).ToArray());
        var body = await StartAsync(sent, 25_500);

        Assert.Equal(25_500, body.AheadLength);
        Assert.Equal(text.Substring(0, 25_500), TakeAhead(body));
        Assert.Equal(text.Substring(25_500, 500), await ReadAsync(body, 1000));
        await body.EndAsync();
    }

    [Fact]
    public async Task WhatIsToComeCostsNothingUntilItDoes()
    {
        var sent = new Sent("one ", "two");
        sent.End();
        var body = await StartAsync(sent, int.MaxValue, contentLength: 500_000_000, serversOwn: false);

        Assert.Equal(7, body.AheadLength);
        Assert.InRange(sent.LargestBuffer, 1, 10_000);
        await body.EndAsync();
    }

    [Fact]
    public async Task NothingIsReadBeforeAspNetAsks()
    {
        var sent = new Sent("one ", "two");
        var body = await StartAsync(sent, 0, contentLength: 7);
        Assert.Equal(0, body.AheadLength);
        Assert.Equal(7, body.Length);
        Assert.Equal(0, sent.Reads);

        // the next block only once the last has been taken
        Assert.Equal("o", await ReadAsync(body, 1));
        Assert.Equal("ne ", await ReadAsync(body, 100));
        Assert.Equal(1, sent.Reads);
        Assert.Equal("two", await ReadAsync(body, 100));
        Assert.Equal(2, sent.Reads);

        // and ASP.NET waits for that, not for what came before it
        Assert.Equal(NativeBridgeTable.Wait, Read(body, new byte[10]));
        Assert.False(ready.WaitOne(0));
        await body.EndAsync();
    }

    [Fact]
    public async Task ServerIsReadOutsideTheContextAspNetAsksIn()
    {
        // of which impersonation is part
        var context = new AsyncLocal<string>();
        string? seen = "nothing";
        var sent = new Sent("one") { Reading = () => seen = context.Value };
        var body = await StartAsync(sent, 0);

        context.Value = "ASP.NET's";
        Assert.Equal("one", await ReadAsync(body, 10));
        Assert.Null(seen);
        await body.EndAsync();
    }

    [Fact]
    public async Task ContextIsLeftToTheThreadThatWritesTheResponse()
    {
        var sent = new Sent("one ", "two");
        var body = await StartAsync(sent, 4);
        TakeAhead(body);
        var uses = features.Uses;

        Assert.Equal("two", await ReadAsync(body, 10));
        sent.Fail(new IOException("The client has gone."));
        Assert.Equal(-400, await ReadStatusAsync(body));
        Assert.Equal(uses, features.Uses);
        await body.EndAsync();
    }

    [Theory]
    [InlineData(413)]
    [InlineData(408)]
    public async Task ServersReasonForRefusingTheRestReachesAspNet(int status)
    {
        var sent = new Sent("one");
        var body = await StartAsync(sent, 3);
        TakeAhead(body);

        sent.Fail(Refusal(status));
        Assert.Equal(-status, await ReadStatusAsync(body));

        // and again, should it ask again
        Assert.Equal(-status, await ReadStatusAsync(body));
        await body.EndAsync();
    }

    [Theory]

    // it has gone, or sent what can't be decompressed
    [InlineData(typeof(IOException))]
    [InlineData(typeof(InvalidDataException))]
    public async Task ClientsFaultReachesAspNetAsABadRequest(Type failure)
    {
        // never as the end, after which the body would look whole
        var sent = new Sent("one");
        var body = await StartAsync(sent, 3);
        TakeAhead(body);

        sent.Fail((Exception)Activator.CreateInstance(failure)!);
        Assert.Equal(-400, await ReadStatusAsync(body));
        Assert.Empty(log.Entries);
        await body.EndAsync();
    }

    [Fact]
    public async Task MiddlewaresFaultIsLogged()
    {
        // as the application hears only that the body could not be read
        var sent = new Sent("one");
        var body = await StartAsync(sent, 3, serversOwn: false);
        TakeAhead(body);

        sent.Fail(new InvalidOperationException("A mistake."));
        Assert.Equal(-500, await ReadStatusAsync(body));
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains("/upload"));
        await body.EndAsync();
    }

    [Fact]
    public async Task ReadAspNetGaveUpWaitingForEndsWithTheRequest()
    {
        var sent = new Sent();
        var body = await StartAsync(sent, 0);
        Assert.Equal(NativeBridgeTable.Wait, Read(body, new byte[10]));
        await sent.HasBegunToReadAsync();

        // the server must have the body to itself afterwards
        await EndsAsync(body.EndAsync());
        Assert.False(sent.IsReading);
        Assert.False(connection.IsAborted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SoDoesOneTheServerRefusesToEnd(bool serversOwn)
    {
        // which Kestrel does once the connection is aborted, as that has ended the read; on a timer's thread it would take the
        // process with it
        var sent = new Sent() { Cancelling = () => throw new InvalidOperationException("The connection is aborted.") };
        var body = await StartAsync(sent, 0, serversOwn: serversOwn);
        Assert.Equal(NativeBridgeTable.Wait, Read(body, new byte[10]));
        await sent.HasBegunToReadAsync();

        await EndsAsync(body.EndAsync());
        Assert.False(sent.IsReading);
    }

    [Fact]
    public async Task EventIsClosedWithTheRequest()
    {
        // to which the host has a handle of its own meanwhile
        var body = await StartAsync(new Sent(), 0);
        Assert.Equal(NativeBridgeTable.Wait, Read(body, new byte[10]));
        Assert.Equal(2, KernelObject.CountHandles(ready.SafeWaitHandle));
        await EndsAsync(body.EndAsync());
        Assert.Equal(1, KernelObject.CountHandles(ready.SafeWaitHandle));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatIsLeftIsReadBesideTheResponse(bool waited)
    {
        var sent = new Sent("one ");
        var body = await StartAsync(sent, 4);
        TakeAhead(body);
        if (waited)
            Assert.Equal(NativeBridgeTable.Wait, Read(body, new byte[10]));

        // many a client takes none of a response before it has sent all of the request
        body.Leave();
        sent.Add("two ");
        sent.Add("three");
        sent.End();
        var stopwatch = Stopwatch.StartNew();
        while (body.IsLeft)
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), "After 30 seconds the body had not been read to its end.");
            await Task.Delay(10);
        }

        await EndsAsync(body.EndAsync());
        Assert.False(connection.IsAborted);
    }

    [Theory]

    // the server asks that client to send no more, and this one waits to be told to send any
    [InlineData("HTTP/2", false)]
    [InlineData("HTTP/1.1", true)]
    public async Task NothingIsReadThatWouldNotComeByItself(string protocol, bool expectsContinue)
    {
        var sent = new Sent("one");
        var body = await StartAsync(sent, 0, contentLength: 3, protocol: protocol, expectsContinue: expectsContinue);

        body.Leave();
        await Task.Delay(100);
        Assert.Equal(0, sent.Reads);
        await body.EndAsync();
    }

    [Fact]
    public async Task ReadAndResponseBeginInTurn()
    {
        var sent = new Sent("one ", "two");
        var body = await StartAsync(sent, 0, contentLength: 7, serversOwn: false, expectsContinue: true);

        // the response's
        await body.Turn!.WaitAsync();
        Assert.Equal(NativeBridgeTable.Wait, Read(body, new byte[10]));
        await Task.Delay(100);
        Assert.Equal(0, sent.Reads);
        body.Turn.Release();
        Assert.Equal("one ", await ReadAsync(body, 10));

        // and the read's, from when ASP.NET asks
        for (var reads = 1; reads < 100; reads++)
        {
            sent.Add("more");
            Assert.Equal(NativeBridgeTable.Wait, Read(body, new byte[10]));
            await body.Turn.WaitAsync();
            Assert.Equal(reads + 1, sent.Reads);
            body.Turn.Release();
            await ReadAsync(body, 10);
        }

        await body.EndAsync();
    }

    [Fact]
    public async Task OnlyAClientThatMayWaitToBeToldToSendNeedsThat()
    {
        var body = await StartAsync(new Sent("one"), 3);
        Assert.Null(body.Turn);
        await body.EndAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestIsReadAndDropped(bool waited)
    {
        var sent = new Sent("one ");
        var body = await StartAsync(sent, 4);
        TakeAhead(body);
        if (waited)
            Assert.Equal(NativeBridgeTable.Wait, Read(body, new byte[10]));

        Assert.True(body.IsLeft);
        var ending = body.EndAsync(readOn: true);
        sent.Add("two ");
        sent.Add("three");
        await Task.Delay(100);
        Assert.False(ending.IsCompleted);

        sent.End();
        await EndsAsync(ending);
        Assert.False(body.IsLeft);
        Assert.False(connection.IsAborted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestThatDoesNotComeCostsTheConnection(bool waited)
    {
        var sent = new Sent();
        var body = await StartAsync(sent, 0);
        if (waited)
            Assert.Equal(NativeBridgeTable.Wait, Read(body, new byte[10]));

        // after 2 minutes, or 5 seconds once the host stops, which waits for it
        Assert.Equal(TimeSpan.FromMinutes(2), RequestBody.DrainTime);
        using var stopping = new CancellationTokenSource();
        var ending = body.EndAsync(readOn: true, stopping.Token);
        await Task.Delay(100);
        Assert.False(ending.IsCompleted);
        stopping.Cancel();
        await Task.Delay(1000);
        Assert.False(ending.IsCompleted);
        Assert.False(connection.IsAborted);

        await EndsAsync(ending);
        Assert.True(connection.IsAborted);
        Assert.False(sent.IsReading);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestThatFailsIsTheServersToEnd(bool waited)
    {
        var sent = new Sent();
        var body = await StartAsync(sent, 0);
        if (waited)
            Assert.Equal(NativeBridgeTable.Wait, Read(body, new byte[10]));

        // which closes the connection, but not before the client has had the response
        var ending = body.EndAsync(readOn: true);
        sent.Add("one ");
        sent.Fail(Refusal(413));
        await EndsAsync(ending);
        Assert.False(connection.IsAborted);
    }

    [Theory]
    [InlineData("HTTP/2")]
    [InlineData("HTTP/3")]
    public async Task RestIsTheServersOverOtherProtocols(string protocol)
    {
        var body = await StartAsync(new Sent("one "), 4, protocol: protocol);
        Assert.False(body.IsLeft);
        await body.EndAsync();
    }

    static async Task EndsAsync(Task ending)
    {
        Assert.Same(ending, await Task.WhenAny(ending, Task.Delay(TimeSpan.FromSeconds(30))));
        await ending;
    }

    [Fact]
    public async Task FailureWhileReadingAheadIsTheServersToAnswer()
    {
        var sent = new Sent("one");
        sent.Fail(Refusal(413));
        await Assert.ThrowsAsync<BadHttpRequestException>(() => StartAsync(sent, 100));
    }

    [Theory]

    // behind middleware too: only where that may have taken the length of a body away is there one to look for
    [InlineData("GET", false)]
    [InlineData("POST", true)]
    public async Task RequestWithoutABodyHasNone(string method, bool serversOwn)
    {
        var context = features.CreateContext();
        if (serversOwn)
            context.Features.Set<IHttpRequestFeature>(new ServersRequest());

        var sent = new Sent();
        context.Request.Method = method;
        context.Request.Body = sent;
        Assert.Null(await RequestBody.StartAsync(context, 100, log.Requests));
        Assert.Equal(0, sent.Reads);
    }

#if !NET

    [Fact]
    public async Task BodyWhoseLengthMiddlewareHasTakenAwayIsThereAllTheSame()
    {
        // Kestrel 2.3 doesn't say so; Kestrel 10 does
        var context = features.CreateContext();
        var sent = new Sent("one ", "two");
        sent.End();
        context.Request.Method = "POST";
        context.Request.Body = sent;
        var body = await RequestBody.StartAsync(context, 100, log.Requests);
        Assert.Equal(7, body!.Length);
        Assert.Equal("one two", TakeAhead(body));
        await body.EndAsync();
    }

#endif

    /// <param name="stream">What the body is read from.</param>
    /// <param name="readAhead">How much of it to read ahead.</param>
    /// <param name="contentLength">The length the client says it has, or <c>null</c> for a chunked one.</param>
    /// <param name="protocol">The request's protocol.</param>
    /// <param name="serversOwn">Whether the stream is the server's, or one middleware has put in its place.</param>
    /// <param name="expectsContinue">Whether the client may wait to be told to send the body.</param>
    async Task<RequestBody> StartAsync(Stream stream, int readAhead, long? contentLength = null, string protocol = "HTTP/1.1", bool serversOwn = true, bool expectsContinue = false)
    {
        var context = features.CreateContext();
        if (serversOwn)
            context.Features.Set<IHttpRequestFeature>(new ServersRequest());

        context.Features.Set<IHttpRequestLifetimeFeature>(connection);
        context.Request.Method = "POST";
        context.Request.Path = "/upload";
        context.Request.Protocol = protocol;
        context.Request.Body = stream;
        context.Request.ContentLength = contentLength;
        if (contentLength == null)
            context.Request.Headers["Transfer-Encoding"] = "chunked";
        if (expectsContinue)
            context.Request.Headers["Expect"] = "100-continue";

        return (await RequestBody.StartAsync(context, readAhead, log.Requests))!;
    }

    static string TakeAhead(RequestBody body)
    {
        var ahead = new byte[body.AheadLength];
        body.TakeAhead(ahead);
        return Encoding.ASCII.GetString(ahead);
    }

    unsafe int Read(RequestBody body, byte[] buffer)
    {
        fixed (byte* b = buffer)
            return body.Read(b, buffer.Length, ready.SafeWaitHandle.DangerousGetHandle());
    }

    /// <summary>
    /// Reads as ASP.NET's side does: waits for the event when told to, and asks again.
    /// </summary>
    async Task<(int Result, string Text)> ReadOnceAsync(RequestBody body, int size)
    {
        var buffer = new byte[size];
        var result = Read(body, buffer);
        while (result == NativeBridgeTable.Wait)
        {
            Assert.True(await Task.Run(() => ready.WaitOne(TimeSpan.FromSeconds(30))), "Nothing came of the read.");
            result = Read(body, buffer);
        }

        return (result, Encoding.ASCII.GetString(buffer, 0, Math.Max(result, 0)));
    }

    async Task<string> ReadAsync(RequestBody body, int size)
    {
        var (result, text) = await ReadOnceAsync(body, size);
        Assert.Equal(text.Length, result);
        return text;
    }

    async Task<int> ReadStatusAsync(RequestBody body) => (await ReadOnceAsync(body, 10)).Result;

    /// <summary>
    /// What the server throws for a body it takes no more of. Kestrel 2.3 lets nobody else make one.
    /// </summary>
    static Exception Refusal(int status) =>
#if NET
        new BadHttpRequestException("Refused.", status);
#else
        (Exception)Activator.CreateInstance(typeof(BadHttpRequestException), BindingFlags.Instance | BindingFlags.NonPublic, null, ["Refused.", status, default(RequestRejectionReason)], CultureInfo.InvariantCulture);
#endif

    /// <summary>
    /// A request as the server has it whose streams are the test's: of the same assembly.
    /// </summary>
    sealed class ServersRequest : HttpRequestFeature;

    sealed class Connection : IHttpRequestLifetimeFeature
    {

        public bool IsAborted { get; private set; }

        public CancellationToken RequestAborted { get; set; }

        public void Abort() => IsAborted = true;

    }

    /// <summary>
    /// What a client has sent so far: a read gets the next part, or waits for it.
    /// </summary>
    sealed class Sent : Stream
    {

        readonly ConcurrentQueue<object> parts = new ConcurrentQueue<object>();
        readonly SemaphoreSlim available = new SemaphoreSlim(0);
        ArraySegment<byte> rest = new ArraySegment<byte>([]);
        bool ended;

        public Sent(params string[] parts)
        {
            foreach (var part in parts)
                Add(part);
        }

        public int Reads { get; private set; }

        public bool IsReading { get; private set; }

        /// <summary>
        /// The length of the longest array it was asked to read into.
        /// </summary>
        public int LargestBuffer { get; private set; }

        /// <summary>
        /// Called as a read begins.
        /// </summary>
        public Action? Reading { get; set; }

        /// <summary>
        /// Called as a read is cancelled, though the read may have ended by then.
        /// </summary>
        public Action? Cancelling { get; set; }

        void Enqueue(object part)
        {
            parts.Enqueue(part);
            available.Release();
        }

        /// <summary>
        /// Returns once a read waits for the next part, for a test that cancels one.
        /// </summary>
        public async Task HasBegunToReadAsync()
        {
            for (var i = 0; !IsReading; i++)
            {
                Assert.True(i < 3000, "After 30 seconds nothing reads the body.");
                await Task.Delay(10);
            }
        }

        public void Add(string part) => Enqueue(Encoding.ASCII.GetBytes(part));

        public void End() => Enqueue(Array.Empty<byte>());

        public void Fail(Exception e) => Enqueue(e);

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            // .NET 10's reader asks for nothing first, which says when there is something
            if (count > 0)
                Reads++;

            LargestBuffer = Math.Max(LargestBuffer, buffer.Length);
            Reading?.Invoke();
            if (rest.Count == 0 && !ended)
            {
                // for as long as the token's source lasts: the wait's own registration may run first, and end the read, which
                // would take this one back before it ran
                if (Cancelling != null)
                    cancellationToken.Register(Cancelling);

                IsReading = true;
                try
                {
                    await available.WaitAsync(cancellationToken);
                }
                finally
                {
                    IsReading = false;
                }

                Assert.True(parts.TryDequeue(out var part));
                rest = new ArraySegment<byte>(part as byte[] ?? throw (Exception)part);
                ended = rest.Count == 0;
            }

            var read = Math.Min(count, rest.Count);
            Array.Copy(rest.Array!, rest.Offset, buffer, offset, read);
            rest = new ArraySegment<byte>(rest.Array!, rest.Offset + read, rest.Count - read);
            return read;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    }

}
