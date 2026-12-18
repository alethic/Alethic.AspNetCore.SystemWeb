using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Logging;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

#if NET
using System.IO.Pipelines;

using Microsoft.AspNetCore.RequestDecompression;
using Microsoft.Extensions.DependencyInjection;
#else
using System.Reflection;

using Microsoft.AspNetCore.Server.Kestrel.Core;
#endif

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// The body of one request. The first part of it, all of a small one, is read before ASP.NET gets the request and goes
/// along with it, as under IIS; the rest is read a block at a time, each when ASP.NET has taken the last and asks for more,
/// so a client sends no faster than the application reads. What the application leaves is read all the same, and dropped.
/// </summary>
/// <remarks>
/// ASP.NET asks on a thread of its own, which may be impersonating someone and may be aborted: so the server is only ever
/// read on one of the thread pool's, and ASP.NET waits on its own side, for an event. Neither thread touches the
/// <see cref="HttpContext"/>, which is for one thread at a time, and by then for the one that writes the response.
/// </remarks>
sealed class RequestBody
{

    const int BlockSize = 64 * 1024;

    /// <summary>
    /// How long to read on in a body the application has left, once the response is complete: as long as HTTP.sys does for
    /// IIS.
    /// </summary>
    internal static readonly TimeSpan DrainTime = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long once the host stops, which waits for it: as long as Kestrel reads on by itself at any other time.
    /// </summary>
    static readonly TimeSpan StopTime = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The most that is ever read before ASP.NET gets the request, as it all goes into one array.
    /// </summary>
    const int MaxReadAhead = 1 << 30;

    readonly HttpContext context;
    readonly RequestLog log;
    readonly string path;
    readonly string requestId;
    readonly bool isHttp1;
    readonly SemaphoreSlim? turn;
    readonly Stream stream;
    readonly CancellationTokenSource leaving = new CancellationTokenSource();
#if NET
    // the server's own, if nothing has taken its place: of any other stream a reader would have no more than 4 KB at a time
    readonly PipeReader? reader;
#endif

    // the body's length, if the server is sure to end it there, or -1; and how much of it has been read
    readonly long sureLength;
    long received;

    // guards the fields below it, but for the block while it is being read
    readonly object blockLock = new object();
    byte[]? block;
    int start;
    int count;
    bool begun;
    bool left;
    bool ended;
    int failure;
    TaskCompletionSource<bool>? reading;
    Task? firstTurn;
    EventWaitHandle? ready;

    RequestBody(HttpContext context, RequestLog log)
    {
        this.context = context;
        this.log = log;
        path = RequestState.PathOf(context);
        requestId = context.TraceIdentifier;
        isHttp1 = context.Request.Protocol?.StartsWith("HTTP/1", StringComparison.OrdinalIgnoreCase) == true;
        if (string.Equals(context.Request.Headers["Expect"], "100-continue", StringComparison.OrdinalIgnoreCase))
            turn = new SemaphoreSlim(1, 1);

        stream = context.Request.Body;
#if NET
        if (ServerStream.IsRequestBody(context))
            reader = context.Request.BodyReader;
#endif
        sureLength = EndsAtItsLength(context) ? context.Request.ContentLength ?? -1 : -1;
    }

    /// <summary>
    /// Whether the body comes straight from HTTP.sys, which ends it where its <c>Content-Length</c> says. There it has to be
    /// known to have ended once all of it has come: HTTP.sys ends the request as the last write of the response begins, and a
    /// read of the body after that fails, on which the server aborts the request, which cancels that write and resets the
    /// connection in the middle of the response. ASP.NET reads no further than the <c>Content-Length</c>, so a body it has read
    /// whole would be read on for its end, beside the writing of the response.
    /// </summary>
    static bool EndsAtItsLength(HttpContext context) =>
        context.Features.Get<IHttpRequestFeature>()?.GetType().Namespace == "Microsoft.AspNetCore.Server.HttpSys" && ServerStream.IsRequestBody(context);

    /// <summary>
    /// Begins to read the request's body: up to <paramref name="readAhead"/> bytes, or to its end. Returns <c>null</c> for a
    /// request without one. The caller ends it with <see cref="EndAsync"/>. Throws what reading threw, which
    /// <see cref="StatusOf"/> says what to answer with.
    /// </summary>
    public static async Task<RequestBody?> StartAsync(HttpContext context, int readAhead, RequestLog log)
    {
        if (!CanHaveBody(context))
            return null;

        var body = new RequestBody(context, log);
        await body.ReadAheadAsync(Math.Min(readAhead, MaxReadAhead));
        return body;
    }

    static bool CanHaveBody(HttpContext context)
    {
        var request = context.Request;
#if NET
        // HTTP/2 and HTTP/3 have no chunked coding, and a body there need not come with a length
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
            return true;
#else
        // middleware that changes the body may have taken its length away, and the server doesn't say that there was one
        if (request.ContentLength == null && !ServerStream.IsRequestBody(context) && !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
            return true;
#endif

        return request.ContentLength > 0 || request.Headers.ContainsKey("Transfer-Encoding");
    }

    /// <summary>
    /// For a client that waits to be told to send the body, or might (<c>Expect: 100-continue</c>); <c>null</c> for any other.
    /// The server tells it as it is asked for a body that isn't there, unless the response has started, and looks at that
    /// without a lock, as an application does one thing after the other. Here the two go on at once. So each is begun with this
    /// in hand, or the server could tell the client in the middle of the response.
    /// </summary>
    public SemaphoreSlim? Turn => turn;

    /// <summary>
    /// How many bytes were read ahead.
    /// </summary>
    public int AheadLength { get; private set; }

    /// <summary>
    /// Whether that was all.
    /// </summary>
    public bool IsAllAhead { get; private set; }

    /// <summary>
    /// The length of it all, or -1 if there is more than was read ahead and nobody knows how much: the client didn't say, or
    /// what it said is the length of another body, as the host has decompressed this one.
    /// </summary>
    public long Length
    {
        get
        {
            if (IsAllAhead)
                return AheadLength;

            var length = MayBeDecompressed(context) ? null : context.Request.ContentLength;
            return length >= AheadLength ? length.Value : -1;
        }
    }

    /// <summary>
    /// Reads until there is as much as asked for, or no more to come, which the body itself says: a <c>Content-Length</c> may
    /// be that of another. The array grows as data arrives: what a client says it will send costs nothing until it does.
    /// </summary>
    async Task ReadAheadAsync(int size)
    {
        try
        {
            while (!ended && AheadLength < size)
            {
                if (block == null || block.Length == AheadLength)
                    Grow(size);

                int read;
                begun = true;
                (read, ended) = await ReadAsync(block!, AheadLength, Math.Min(block!.Length, size) - AheadLength);
                AheadLength += read;
            }

            IsAllAhead = ended;
        }
        catch
        {
            // which the server answers, as ASP.NET never gets the request
            ReturnBlock();
            throw;
        }
    }

    void Grow(int most)
    {
        var larger = ArrayPool<byte>.Shared.Rent((int)Math.Min(most, Math.Max(AheadLength * 2L, 4096)));
        if (block != null)
            new ReadOnlySpan<byte>(block, 0, AheadLength).CopyTo(larger);

        ReturnBlock();
        block = larger;
    }

    void ReturnBlock()
    {
        if (block is { } b)
        {
            block = null;
            ArrayPool<byte>.Shared.Return(b);
        }
    }

    /// <summary>
    /// Copies what was read ahead to <paramref name="target"/>, which then has it: <see cref="Read"/> goes on after it.
    /// </summary>
    public void TakeAhead(Span<byte> target)
    {
        new ReadOnlySpan<byte>(block, 0, AheadLength).CopyTo(target);
        ReturnBlock();
    }

    /// <summary>
    /// Reads on for ASP.NET: see <see cref="NativeBridgeTable.ReadBody"/>.
    /// </summary>
    public unsafe int Read(byte* buffer, int size, IntPtr readyEvent)
    {
        lock (blockLock)
        {
            if (count > 0)
            {
                var read = Math.Min(size, count);
                new ReadOnlySpan<byte>(block, start, read).CopyTo(new Span<byte>(buffer, read));
                start += read;
                count -= read;
                return read;
            }

            if (ended)
                return 0;

            if (failure != 0)
                return -failure;

            ready ??= HandleDuplicate.OfEvent(readyEvent);
            ready.Reset();
            BeginReading();
            return NativeBridgeTable.Wait;
        }
    }

    /// <summary>
    /// Has a thread of the thread pool's read on, if none does yet and there may be more. Called under the lock, for which
    /// whatever comes of that then waits.
    /// </summary>
    void BeginReading()
    {
        if (reading != null || ended || failure != 0)
            return;

        // without ASP.NET's execution context, of which impersonation is part
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ThreadPool.UnsafeQueueUserWorkItem(_ => ReadOnAsync(), null);
        reading = done;
        begun = true;

        // which comes before that of a response flushed from here on
        firstTurn = turn?.WaitAsync();
    }

    /// <summary>
    /// Reads the next block, and tells ASP.NET's side that something has come of it; and once ASP.NET has left the body, every
    /// block after it, which it drops. Throws nothing.
    /// </summary>
    async void ReadOnAsync()
    {
        TaskCompletionSource<bool>? done = null;
        while (done == null)
        {
            var read = 0;
            var end = false;
            var status = 0;
            try
            {
                (read, end) = await ReadInTurnAsync();
            }
            catch (Exception e)
            {
                status = StatusOf(e);
                if (status == StatusCodes.Status500InternalServerError)
                    TryLog(e);
            }

            lock (blockLock)
            {
                start = 0;
                count = read;
                ended = end;
                failure = status;
                if (left && !ended && failure == 0)
                    continue;

                done = reading!;
                reading = null;
                ready?.Set();
            }
        }

        done.SetResult(true);
    }

    /// <summary>
    /// Reads the next block, beginning as its <see cref="Turn"/> comes.
    /// </summary>
    async Task<(int Read, bool End)> ReadInTurnAsync()
    {
        if (turn != null)
        {
            Task mine;
            lock (blockLock)
            {
                mine = firstTurn ?? turn.WaitAsync();
                firstTurn = null;
            }

            await mine;
        }

        Task<(int, bool)> read;
        try
        {
            block ??= ArrayPool<byte>.Shared.Rent(BlockSize);
            read = ReadAsync(block, 0, block.Length);
        }
        finally
        {
            turn?.Release();
        }

        return await read;
    }

    /// <summary>
    /// Reads at least one byte, unless there is none left. Returns how many, and whether they were the last, if that shows.
    /// </summary>
    async Task<(int Read, bool End)> ReadAsync(byte[] buffer, int offset, int size)
    {
        var (read, end) = await ReadServerAsync(buffer, offset, size);
        received += read;
        return (read, end || received == sureLength);
    }

    /// <summary>
    /// Whoever asked for the rest hears only that it could not be read. Logged off the request's own flow, so with its ID.
    /// </summary>
    void TryLog(Exception e)
    {
        using (log.BeginRequestScope(requestId, path))
            log.BodyReadFailed(e, path);
    }

    /// <summary>
    /// Whether there is more of it that the application has not read, and that only reading gets out of the way: over HTTP/2
    /// and HTTP/3 the server asks the client to send no more.
    /// </summary>
    public bool IsLeft
    {
        get
        {
            lock (blockLock)
                return isHttp1 && !ended && failure == 0;
        }
    }

    /// <summary>
    /// ASP.NET has ended the request, and will ask for no more. Begins to read what the application has left of the body, and
    /// to drop it, while the response is still being written: many a client sends all of the body before it looks at the
    /// response, and as it takes none of a long one until then, neither would ever get to its end.
    /// </summary>
    public void Leave()
    {
        lock (blockLock)
        {
            // a client that waits to be told to send the body sends none meanwhile, and the first read would tell it to
            if (!isHttp1 || turn != null && !begun)
                return;

            left = true;
            BeginReading();
        }
    }

    /// <summary>
    /// Ends the request's use of the body, which the server then has to itself. With <paramref name="readOn"/>, not before
    /// what the application has left of it has been read: many a client never sees the response if the connection closes
    /// while it still sends, and the server by itself would read on for 5 seconds only. Throws nothing.
    /// </summary>
    /// <param name="readOn">Whether to read on, which takes a response that is complete.</param>
    /// <param name="stopping">Cancelled once the host stops.</param>
    public async Task EndAsync(bool readOn = false, CancellationToken stopping = default)
    {
        Task? pending;
        lock (blockLock)
        {
            if (readOn)
            {
                left = true;
                BeginReading();
            }

            // what ASP.NET has given up waiting for is still under way
            pending = reading?.Task;
        }

        if (pending != null)
        {
            if (readOn)
                await WaitForRestAsync(pending, stopping);
            else
                TryCancelRead();

            await pending;
        }

        ready?.Dispose();
        ReturnBlock();
    }

    async Task WaitForRestAsync(Task rest, CancellationToken stopping)
    {
        // each registration ends before what it uses does, waiting for a callback under way
        using var limit = new CancellationTokenSource(DrainTime);
        using var onStopping = stopping.Register(() => limit.CancelAfter(StopTime));
        using var onLimit = limit.Token.Register(TryCancelRead);
        await rest;

        // without the rest the connection is of no use, and the server by itself would read on for a while more. If the client
        // has gone, or has sent something malformed or more than the server takes, the server closes it without this, after
        // what it has still to send
        if (!ended && limit.IsCancellationRequested)
            context.Abort();
    }

    /// <summary>
    /// Has the read that is under way, or the next, end with nothing. Throws nothing: the limit's timer calls it too, where an
    /// exception would end the process.
    /// </summary>
    void TryCancelRead()
    {
        try
        {
            CancelRead();
        }
        catch
        {
            // the connection is aborted, which has ended the read
        }
    }

#if NET

    /// <summary>
    /// Whether ASP.NET Core's request decompression may have put its stream in the place of the body: it leaves the
    /// <c>Content-Length</c>, which is the compressed body's. Where other middleware has then put its own stream in the place of
    /// that, nothing tells, so only the server's own is sure to be none.
    /// </summary>
    static bool MayBeDecompressed(HttpContext context) =>
        !ServerStream.IsRequestBody(context) && context.RequestServices?.GetService<IRequestDecompressionProvider>() != null;

    /// <summary>
    /// Reads at least one byte from the server, unless there is none left. Returns how many, and whether they were the last,
    /// if that shows.
    /// </summary>
    async Task<(int Read, bool End)> ReadServerAsync(byte[] buffer, int offset, int size)
    {
        while (reader != null)
        {
            var result = await reader.ReadAsync();
            var data = result.Buffer;
            if (result.IsCanceled)
            {
                reader.AdvanceTo(data.Start);
                throw new OperationCanceledException();
            }

            if (!data.IsEmpty || result.IsCompleted)
            {
                var read = (int)Math.Min(data.Length, size);
                var end = result.IsCompleted && read == data.Length;
                data = data.Slice(0, read);
                data.CopyTo(buffer.AsSpan(offset));
                reader.AdvanceTo(data.End);
                return (read, end);
            }

            reader.AdvanceTo(data.End);
        }

        var count = await stream.ReadAsync(buffer, offset, size, leaving.Token);
        return (count, count == 0);
    }

    void CancelRead()
    {
        // a token would leave the server's reader as if the read were still under way, and cost the connection
        if (reader != null)
            reader.CancelPendingRead();
        else
            leaving.Cancel();
    }

    /// <summary>
    /// The status the server refuses the rest with, if it does.
    /// </summary>
    static int? RefusalOf(Exception e) => (e as BadHttpRequestException)?.StatusCode;

#else

    static bool MayBeDecompressed(HttpContext context) => false;

    /// <summary>
    /// Reads at least one byte from the server, unless there is none left. Returns how many, and whether there were none.
    /// </summary>
    async Task<(int Read, bool End)> ReadServerAsync(byte[] buffer, int offset, int size)
    {
        var read = await stream.ReadAsync(buffer, offset, size, leaving.Token);
        return (read, read == 0);
    }

    void CancelRead() => leaving.Cancel();

    static readonly PropertyInfo? refusal = typeof(BadHttpRequestException).GetProperty("StatusCode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    /// <summary>
    /// The status the server refuses the rest with, if it does. Kestrel 2.3 keeps it to itself.
    /// </summary>
    static int? RefusalOf(Exception e) => e is BadHttpRequestException ? refusal?.GetValue(e) as int? : null;

#endif

    /// <summary>
    /// The status that says why the body can't be read on: the server's own, if it refuses the rest; 400, if the client has gone,
    /// or what it sends can't be decompressed; or 500, as with middleware whose stream in the place of the server's fails.
    /// </summary>
    public static int StatusOf(Exception e) =>
        RefusalOf(e) ?? (e is IOException or OperationCanceledException or InvalidDataException ? StatusCodes.Status400BadRequest : StatusCodes.Status500InternalServerError);

}
