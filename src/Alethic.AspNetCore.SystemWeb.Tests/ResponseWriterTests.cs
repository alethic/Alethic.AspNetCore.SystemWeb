using System;
using System.Buffers;
using System.Globalization;
using System.IO;
#if NET
using System.IO.Pipelines;
#endif
using System.Linq;
#if NET
using System.Net;
using System.Net.Sockets;
#endif
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

#if NET
using Microsoft.AspNetCore.Connections.Features;
#endif
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What becomes of a response that can't be written as ASP.NET hands it over, with a context standing in for Kestrel's that
/// records an abort.
/// </summary>
public sealed class ResponseWriterTests : IDisposable
{

    readonly DefaultHttpContext context = new DefaultHttpContext();
    readonly Lifetime lifetime = new Lifetime();
    readonly LogCapture log = new LogCapture();
    readonly RequestState state;
    readonly ResponseWriter writer;

    public ResponseWriterTests()
    {
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        state = new RequestState(context, log.Requests);
        writer = new ResponseWriter(state);
    }

    public void Dispose() => state.Free();

    /// <summary>
    /// Queues the parts of a response, of 10 bytes each: one with the head, then as many more as asked for, the last of them
    /// the end.
    /// </summary>
    void Queue(int parts, params string[] headers)
    {
        for (var i = 0; i < parts; i++)
            state.Chunks.Writer.TryWrite(CreateChunk(i == 0 ? headers : null, end: i == parts - 1));

        state.Chunks.Writer.TryComplete();
    }

    static ResponseChunk CreateChunk(string[]? headers, bool end) =>
        new ResponseChunk() { StatusCode = headers == null ? 0 : 200, Headers = headers, Body = ArrayPool<byte>.Shared.Rent(10), BodyLength = 10, Remaining = 10, End = end };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponseAspNetCouldNotHandOverIsNeverTakenForAWholeOne(bool started)
    {
        if (started)
            context.Features.Set<IHttpResponseFeature>(new StartedResponse());

        state.Chunks.Writer.TryWrite(new ResponseChunk() { Failed = true, End = true });
        state.Chunks.Writer.TryComplete();
        await writer.WriteAsync();

        // a status of its own while there can be one; why is ASP.NET's side's to say, unless the client had gone
        Assert.Equal(started, lifetime.Aborted);
        Assert.Equal(started ? 200 : 500, context.Response.StatusCode);
        Assert.Contains(log.Entries, entry => entry.StartsWith("Debug Alethic.AspNetCore.SystemWeb.Requests: ASP.NET could not finish its response to /", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Entries, entry => !entry.StartsWith("Debug ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FailedWriteAfterTheStartSaysHowMuchHadGoneOut()
    {
        context.Features.Set<IHttpResponseFeature>(new StartedResponse());
        context.Response.Body = new ResponseStream() { Writing = write => { if (write == 2) throw new InvalidOperationException(); } };
        Queue(5);
        await writer.WriteAsync();

        Assert.True(lifetime.Aborted);
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error Alethic.AspNetCore.SystemWeb.Requests: Writing ASP.NET's response to / failed after 10 bytes of its body had gone out;", StringComparison.Ordinal));
    }

    [Theory]

    // the client's fault, and something else's
    [InlineData(typeof(IOException), false)]
    [InlineData(typeof(OperationCanceledException), false)]
    [InlineData(typeof(InvalidOperationException), true)]
    public async Task WhatComesAfterAFailedWriteIsTakenAllTheSame(Type failure, bool logged)
    {
        // or ASP.NET would wait for ever for room
        var body = new ResponseStream() { Writing = write => { if (write == 2) throw (Exception)Activator.CreateInstance(failure)!; } };
        context.Response.Body = body;
        Queue(5);
        await writer.WriteAsync();

        Assert.False(state.Chunks.Reader.TryRead(out _));
        Assert.Equal(2, body.Writes);
        Assert.Equal(logged, log.Entries.Any(entry => !entry.StartsWith("Debug", StringComparison.Ordinal)));

        // and from the first failure on, ASP.NET takes the client for gone, before it has room to go on
        Assert.False(state.IsClientConnected);
    }

#if NET
    [Fact]
    public async Task ClientCountsAsGoneOnceTheServerTakesNoMore()
    {
        // which Kestrel says in what a flush returns, and with its tokens only later, from the thread pool: meanwhile it takes
        // what is written without a word, and ASP.NET must not be given room as if all of it had gone out
        const int Length = 1_000_000;
        var body = new ResponseStream();
        var server = new ServersWriter(body, completedFrom: 2);
        context.Features.Set<IHttpResponseFeature>(server);
        context.Features.Set<IHttpResponseBodyFeature>(server);
        state.Chunks.Writer.TryWrite(new ResponseChunk() { StatusCode = 200, Headers = [], Body = ArrayPool<byte>.Shared.Rent(Length), BodyLength = Length, Remaining = Length, End = true });
        state.Chunks.Writer.TryComplete();
        await writer.WriteAsync();

        Assert.Equal(2, body.Writes);
        Assert.False(state.IsClientConnected);
        Assert.False(lifetime.RequestAborted.IsCancellationRequested);
    }

    [Fact]
    public async Task ClientMayLeaveOnceTheResponseIsWhole()
    {
        // as it has all of it: Kestrel says that the connection takes no more then too
        const int Length = 1_000_000;
        var body = new ResponseStream();
        var server = new ServersWriter(body, completedFrom: 8);
        context.Features.Set<IHttpResponseFeature>(server);
        context.Features.Set<IHttpResponseBodyFeature>(server);
        state.Chunks.Writer.TryWrite(new ResponseChunk() { StatusCode = 200, Headers = ["Content-Length", Length.ToString(CultureInfo.InvariantCulture)], Body = ArrayPool<byte>.Shared.Rent(Length), BodyLength = Length, Remaining = Length, End = true });
        state.Chunks.Writer.TryComplete();
        await writer.WriteAsync();

        Assert.Equal(Length, body.Length);
        Assert.True(state.IsClientConnected);
        Assert.True(await writer.TryCompleteAsync());
    }
#endif

    [Fact]
    public async Task NothingIsWrittenForAClientThatHasGone()
    {
        var body = new ResponseStream();
        context.Response.Body = body;
        lifetime.Leave();
        Queue(3);
        await writer.WriteAsync();

        Assert.False(state.Chunks.Reader.TryRead(out _));
        Assert.Equal(0, body.Writes);
        Assert.False(await writer.TryCompleteAsync());
    }

    [Theory]

    // while the first file is written, and before the second is
    [InlineData(0)]
    [InlineData(1)]
    public async Task NoFileIsReadForAClientThatHasGone(int file)
    {
        var body = new ResponseStream() { Writing = write => { if (write == 1) lifetime.Leave(); } };
        context.Response.Body = body;
        var path = Path.GetTempFileName();
        var streams = Array.Empty<FileStream>();
        try
        {
            File.WriteAllBytes(path, new byte[1_000_000]);

            // kept until the end: on .NET Framework a stream that is collected closes its handle, whoever else has that
            streams = Enumerable.Range(0, 2).Select(_ => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)).ToArray();
            var handles = streams.Select(stream => stream.SafeFileHandle).ToArray();
            for (var i = 0; i < handles.Length; i++)
                state.Chunks.Writer.TryWrite(new ResponseChunk() { StatusCode = i == 0 ? 200 : 0, Headers = [], File = handles[i], FileLength = 1_000_000, Remaining = 1_000_000, End = i == 1 });

            state.Chunks.Writer.TryComplete();
            await writer.WriteAsync();

            // and neither stays open
            Assert.Equal(1, body.Writes);
            Assert.True(handles[file].IsClosed);
        }
        finally
        {
            foreach (var stream in streams)
                stream.Dispose();

            File.Delete(path);
        }
    }

    [Fact]
    public async Task LargePartIsWrittenInPieces()
    {
        // the server copies what it is given, and ASP.NET may go on once most of it has gone
        const int Length = 1_000_000;
        var body = new ResponseStream();
        context.Response.Body = body;
        state.Chunks.Writer.TryWrite(new ResponseChunk() { StatusCode = 200, Headers = [], Body = ArrayPool<byte>.Shared.Rent(Length), BodyLength = Length, Remaining = Length, End = true });
        state.Chunks.Writer.TryComplete();
        await writer.WriteAsync();

        Assert.Equal(Length, body.Length);
        Assert.InRange(body.LargestWrite, 1, 128 * 1024);
    }

    [Theory]
    [InlineData("25", 25, true)]
    [InlineData("30", 30, false)]
    [InlineData("31", 30, false)]
    public async Task ResponseEndsWhereItsHeadSays(string contentLength, int expected, bool isLonger)
    {
        // as Kestrel would take what comes after for a mistake, and abort the connection
        var body = new ResponseStream();
        context.Response.Body = body;
        Queue(3, "Content-Length", contentLength);
        await writer.WriteAsync();

        Assert.Equal(expected, body.Length);
        Assert.False(lifetime.Aborted);
        Assert.Equal(isLonger ? 1 : 0, log.Entries.Count(entry => entry.StartsWith("Warning", StringComparison.Ordinal) && entry.Contains("longer than its Content-Length")));
    }

    [Theory]

    // with nothing sent, or a part, or all
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    public async Task MiddlewareThatHoldsAResponseHearsThatItWasCutShort(int failsAt, bool whole)
    {
        context.Response.Body = new ResponseStream() { Writing = write => { if (write == failsAt) throw new IOException("The client has gone."); } };
        Queue(3);
        await writer.WriteAsync();

        // or a cache would keep what there is of it
        var error = Record.Exception(writer.ThrowIfCut);
        if (whole)
            Assert.Null(error);
        else
            Assert.IsType<IOException>(Assert.IsType<OperationCanceledException>(error).InnerException);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("10")]
    public async Task WhatIsForNobodyIsNoneOfTheResponse(string? contentLength)
    {
        // which it leaves unfinished, unless that was whole by then: no longer than its Content-Length says, in that case
        var body = new ResponseStream();
        context.Response.Body = body;
        state.Chunks.Writer.TryWrite(CreateChunk(contentLength == null ? [] : ["Content-Length", contentLength], end: false));
        var error = CreateChunk(null, end: true);
        error.ForNobody = true;
        state.Chunks.Writer.TryWrite(error);
        state.Chunks.Writer.TryComplete();
        await writer.WriteAsync();

        Assert.Equal(10, body.Length);
        Assert.Equal(contentLength == null ? typeof(OperationCanceledException) : null, Record.Exception(writer.ThrowIfCut)?.GetType());
        Assert.DoesNotContain(log.Entries, entry => !entry.StartsWith("Debug ", StringComparison.Ordinal));
    }

#if NET
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CutBeforeTheStartIsPutDownToTheClientOnlyIfTheConnectionHasGone(bool disposed, bool closed)
    {
        // or Kestrel, whose HTTP layer may not have heard yet that the client has gone, would log what comes out of the
        // library's middleware as an error, and so would ASP.NET Core's exception handlers, which go by the request's token; but
        // whoever gave the request up can still answer it, as long as somebody is there. The socket says that the client has gone
        // where that was reset, and the connection's token where it has closed its side
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(listener.LocalEndPoint!);
        using var accepted = await listener.AcceptAsync();
        context.Features.Set<IConnectionSocketFeature>(new ConnectionSocket(accepted));
        context.Features.Set<IConnectionLifetimeFeature>(new Connection(closed));
        if (disposed)
            accepted.Dispose();

        var given = new RequestState(context, log.Requests);
        try
        {
            var error = CreateChunk([], end: true);
            error.ForNobody = true;
            given.Chunks.Writer.TryWrite(error);
            given.Chunks.Writer.TryComplete();
            var writing = new ResponseWriter(given);
            await writing.WriteAsync();
            Assert.Equal(disposed || closed, lifetime.Aborted);
            Assert.Throws<OperationCanceledException>(writing.ThrowIfCut);
            Assert.Equal(disposed || closed, context.RequestAborted.IsCancellationRequested);
        }
        finally
        {
            given.Free();
        }
    }

    sealed class ConnectionSocket(Socket socket) : IConnectionSocketFeature
    {

        public Socket Socket => socket;

    }

    sealed class Connection(bool closed) : IConnectionLifetimeFeature
    {

        public CancellationToken ConnectionClosed { get => new CancellationToken(closed); set => throw new NotSupportedException(); }

        public void Abort() => throw new NotSupportedException();

    }
#endif

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServerIsToldOfACutByAnAbortAlone(bool started)
    {
        // which it would log besides as a mistake of the application's
        context.Features.Set<IHttpResponseFeature>(started ? new StartedResponse() : new ServersResponse());
        context.Response.Body = new ResponseStream();
        lifetime.Leave();
        Queue(1);
        await writer.WriteAsync();
        var error = Record.Exception(writer.ThrowIfCut);

#if NET
        // Kestrel 10 doesn't; and while nothing has gone out whoever gave the request up can still answer it
        Assert.Equal(started, lifetime.Aborted);
        Assert.Equal(started, error == null);
#else
        Assert.True(lifetime.Aborted);
        Assert.Null(error);
#endif
    }

    [Theory]
    [InlineData("30", true)]
    [InlineData("31", false)]
    public async Task OnlyAWholeResponseIsCompleted(string contentLength, bool whole)
    {
        context.Features.Set<IHttpResponseFeature>(new StartedResponse());
        context.Response.Body = new ResponseStream();
        Queue(3, "Content-Length", contentLength);
        await writer.WriteAsync();
        Assert.Equal(whole, await writer.TryCompleteAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponseStartsInTurnWithTheReadsInTheBody(bool flushed)
    {
        // which have the server tell this client to send the body, unless the response has started
        context.Request.Method = "POST";
        context.Request.ContentLength = 3;
        context.Request.Headers["Expect"] = "100-continue";
        var requestBody = await RequestBody.StartAsync(context, 0, log.Requests);
        await requestBody!.Turn!.WaitAsync();

        var body = new ResponseStream();
        context.Response.Body = body;
        var answering = new RequestState(context, log.Requests, requestBody);
        answering.Chunks.Writer.TryWrite(flushed ? new ResponseChunk() { StatusCode = 200, Headers = [] } : CreateChunk([], end: true));
        answering.Chunks.Writer.TryComplete();
        var writing = new ResponseWriter(answering).WriteAsync();
        await Task.Delay(100);
        Assert.Equal((0, 0), (body.Writes, body.Flushes));

        requestBody.Turn.Release();
        await writing;
        Assert.NotEqual(0, body.Flushes);
        Assert.Equal(1, requestBody.Turn.CurrentCount);
        answering.Free();
        await requestBody.EndAsync();
    }

    /// <summary>
    /// A response as the server has it whose streams are the test's: of the same assembly.
    /// </summary>
    class ServersResponse : HttpResponseFeature;

    sealed class StartedResponse : ServersResponse
    {

        public override bool HasStarted => true;

    }

#if NET
    /// <summary>
    /// A response as Kestrel has it, whose writer's flush says from the given write of the body on that the connection takes
    /// no more, as Kestrel's does once the client has gone.
    /// </summary>
    sealed class ServersWriter(ResponseStream body, int completedFrom) : ServersResponse, IHttpResponseBodyFeature
    {

        bool started;

        // as Kestrel's, once anything has been written
        public override bool HasStarted => started || body.Writes > 0;

        public Stream Stream => body;

        public PipeWriter Writer { get; } = new FlushingWriter(() => body.Writes >= completedFrom);

        public void DisableBuffering()
        {

        }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            started = true;
            return Task.CompletedTask;
        }

        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CompleteAsync() => Task.CompletedTask;

    }

    /// <summary>
    /// Takes nothing itself, and says what <c>completed</c> says when flushed.
    /// </summary>
    sealed class FlushingWriter(Func<bool> completed) : PipeWriter
    {

        public override void Advance(int bytes) => throw new NotSupportedException();

        public override void CancelPendingFlush()
        {

        }

        public override void Complete(Exception? exception = null)
        {

        }

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) =>
            new ValueTask<FlushResult>(new FlushResult(false, completed()));

        public override Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException();

        public override Span<byte> GetSpan(int sizeHint = 0) => throw new NotSupportedException();

    }
#endif

    sealed class Lifetime : IHttpRequestLifetimeFeature
    {

        readonly CancellationTokenSource source = new CancellationTokenSource();

        public Lifetime()
        {
            RequestAborted = source.Token;
        }

        public CancellationToken RequestAborted { get; set; }

        public bool Aborted { get; private set; }

        public void Abort() => Aborted = true;

        /// <summary>
        /// As the client goes.
        /// </summary>
        public void Leave() => source.Cancel();

    }

    /// <summary>
    /// Takes what is written, and says so first.
    /// </summary>
    sealed class ResponseStream : MemoryStream
    {

        /// <summary>
        /// Called with the number of each write, from 1, as it begins.
        /// </summary>
        public Action<int>? Writing { get; set; }

        public int Writes { get; private set; }

        public int LargestWrite { get; private set; }

        public int Flushes { get; private set; }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Writes++;
            LargestWrite = Math.Max(LargestWrite, count);
            Writing?.Invoke(Writes);
            return base.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flushes++;
            return base.FlushAsync(cancellationToken);
        }

    }

}
