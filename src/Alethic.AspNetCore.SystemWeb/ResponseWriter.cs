using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

#if !NET
using System.Threading;

using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http;
#endif

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// Writes ASP.NET's response to one request to the server, part by part as ASP.NET hands it over.
/// </summary>
sealed class ResponseWriter
{

    /// <summary>
    /// How much goes to the server at once. It copies what it is given, so a large response would be in memory twice; but
    /// each piece waits for the one before it, and in pieces of 64 KB a large file took a third longer.
    /// </summary>
    const int PieceSize = 128 * 1024;

    /// <summary>
    /// The last chunk of a chunked body.
    /// </summary>
    static readonly byte[] LastChunk = Encoding.ASCII.GetBytes("0\r\n\r\n");

    readonly RequestState state;
    readonly HttpContext context;
    readonly HttpResponse response;
    readonly ILogger logger;
    bool bodiless;
    bool chunked;
    bool closing;
    bool broken;

    // how much more of the body the head allows, if it says how long that is, and whether there was more
    long? left;
    bool overlong;

    // what cut the response short, if something has
    Exception? cut;

#if !NET
    static readonly byte[] LineEnd = Encoding.ASCII.GetBytes("\r\n");

    // whether it has been logged that Kestrel serves without what says at once that it takes no more: once per process
    static int missingServerStateLogged;

    // whether the chunks are framed here, neither by ASP.NET nor by Kestrel
    bool framing;

    // whether any of the response has come
    bool begun;
#endif

    public ResponseWriter(RequestState state, ILogger logger)
    {
        this.state = state;
        this.logger = logger;
        context = state.Context;
        response = context.Response;
#if !NET
        if (state.MissesServerState && missingServerStateLogged == 0 && Interlocked.Exchange(ref missingServerStateLogged, 1) == 0)
            LogMissingServerState();
#endif
    }

#if !NET
    /// <summary>
    /// Logs that Kestrel 2.3 serves without what <see cref="RequestState.ServerTakesNoMore"/> reads, as it may for every request
    /// after. Throws nothing.
    /// </summary>
    void LogMissingServerState()
    {
        try
        {
            var version = typeof(HttpProtocol).Assembly.GetName().Version;
            var transport = context.Features.Get<IConnectionTransportFeature>()?.GetType().FullName;
            logger.LogWarning("Kestrel {Version} over connections of {Transport} lacks fields of Kestrel 2.3's HTTP layer or sockets transport that say at once that the server takes no more of a response: a flush of ASP.NET's that waited for a slow client may go on once that client has gone, as if all of the response had gone out.", version, transport);
        }
        catch
        {
            // a logger that throws: the request goes on all the same
        }
    }
#endif

    /// <summary>
    /// Writes until the end of the request, and acts on ASP.NET's <c>Response.Close()</c> after the flushes before it. Keeps
    /// taking what comes after a write has failed, so ASP.NET never waits for it in vain. Throws nothing: see
    /// <see cref="ThrowIfCut"/>.
    /// </summary>
    public async Task WriteAsync()
    {
        while (await state.Chunks.Reader.WaitToReadAsync())
        {
            while (state.Chunks.Reader.TryRead(out var chunk))
            {
                try
                {
                    if (!broken)
                        await WriteAsync(chunk);
                }
                catch (Exception e)
                {
                    broken = true;

                    // before the part is taken, which lets ASP.NET go on: so it goes on knowing
                    state.OnWriteFailed();
                    Fail(e);
                }
                finally
                {
                    state.OnTaken(chunk);
                }
            }
        }
    }

    /// <summary>
    /// After <see cref="WriteAsync()"/>: throws if the response was cut short and that shows in nothing else. The client sees
    /// it, as its connection is aborted. But middleware that keeps the response, a cache say, would take what there is of it for
    /// the whole; and while nothing has gone out, whoever gave the request up can still answer it, as ASP.NET Core's request
    /// timeouts do, with 504.
    /// </summary>
    public void ThrowIfCut()
    {
        if (cut == null)
            return;

#if NET
        var shows = response.HasStarted && ServerStream.IsResponseBody(context);
#else
        // only where it must: Kestrel 2.3 logs whatever comes out of the application as an error, also once the client has gone.
        // What is shorter than its Content-Length, caches leave out by themselves
        var shows = !begun || response.ContentLength != null || ServerStream.IsResponseBody(context);
#endif
        if (!shows)
            throw new OperationCanceledException("ASP.NET's response was cut short.", cut, state.Aborted);
    }

    /// <summary>
    /// After <see cref="WriteAsync()"/>, completes the response while the request goes on. Returns <c>false</c> if the client
    /// would not see that: the response ends only with the request, or with the connection, or middleware before this one
    /// holds it back; or if it has failed.
    /// </summary>
    public async Task<bool> TryCompleteAsync()
    {
        if (broken || left > 0 || state.Aborted.IsCancellationRequested)
            return false;

        try
        {
            // whether the head says where the body ends, or chunks do that ASP.NET frames, or this
            var hasEnd = bodiless || chunked || response.ContentLength != null;
#if NET
            // Kestrel chunks any other, for HTTP/1.1, and ends it when it is told the response is complete: not by a stream that
            // middleware has merely put in the place of its own
            if (context.Features.Get<IHttpResponseBodyFeature>() is not StreamResponseBodyFeature)
            {
                if (!hasEnd && HttpProtocol.IsHttp10(context.Request.Protocol))
                    return false;

                await StartInTurnAsync();
                await response.CompleteAsync();
                return response.HasStarted;
            }
#endif
            if (!hasEnd)
                return false;

            await StartInTurnAsync();
            await response.Body.FlushAsync();
            return response.HasStarted;
        }
        catch
        {
            // the client has gone, or the response isn't what its head says, which the server reports as it ends the request
            return false;
        }
    }

    async Task WriteAsync(ResponseChunk chunk)
    {
        state.Aborted.ThrowIfCancellationRequested();
        if (chunk.Failed)
            throw new InvalidOperationException("ASP.NET could not hand its response over.");

        if (chunk.Close)
        {
            Close();
            return;
        }

        if (chunk.StatusCode != 0)
        {
            bodiless = ApplyHead(chunk);
            chunked = !bodiless && IsChunked(response.Headers["Transfer-Encoding"]);
            left = bodiless ? null : response.ContentLength;
#if !NET
            begun = true;

            // Kestrel 2.3 ends its own chunks only as the request ends: too late for a client that sends all of the request's
            // body before it looks at the response, if the connection then closes before that has been read
            if (!bodiless && !chunk.End && state.Body != null && left == null && response.Headers["Transfer-Encoding"].Count == 0
                && context.Request.Protocol == "HTTP/1.1" && ServerStream.IsResponseBody(context))
            {
                response.Headers["Transfer-Encoding"] = "chunked";
                chunked = framing = true;
            }
#endif
        }

        if (chunk.BodyLength > 0 || chunk.File != null || !chunk.End)
            await StartInTurnAsync();

        // none where there can be none: Kestrel refuses it, and for HEAD it is only ASP.NET's chunk framing; and none after a
        // close, for which ASP.NET sends none
        if (!bodiless && !closing)
        {
            // Kestrel refuses that too, at the cost of the connection. So comes ASP.NET's error page after a file that took
            // longer to send than the application's executionTimeout
            if (!overlong && chunk.BodyLength + chunk.FileLength > left)
            {
                overlong = true;
                logger.LogWarning("ASP.NET's response to {Path} is longer than its Content-Length says, and ends there.", context.Request.Path);
            }

            await WriteBodyAsync(chunk);
            if (chunk.File != null)
                await WriteFileAsync(chunk);
        }

        // ASP.NET frames its chunks itself, and after a close leaves out the last
        var lastChunk = closing && chunked;
#if !NET
        lastChunk |= framing;
#endif
        if (chunk.End && lastChunk)
            await response.Body.WriteAsync(LastChunk, 0, LastChunk.Length);

        if (!chunk.End)
            await response.Body.FlushAsync();
    }

    /// <summary>
    /// Starts the response, if it hasn't, in its turn with the reads in the request's body: see <see cref="RequestBody.Turn"/>.
    /// </summary>
    async Task StartInTurnAsync()
    {
        if (state.Body?.Turn is not { } turn || response.HasStarted)
            return;

        await turn.WaitAsync();
        try
        {
#if NET
            await response.StartAsync();
#else
            await response.Body.FlushAsync();
#endif
        }
        finally
        {
            turn.Release();
        }
    }

    /// <summary>
    /// Ends the response for ASP.NET's <c>Response.Close()</c>.
    /// </summary>
    void Close()
    {
        if (!response.HasStarted)
        {
            // nothing flushed before it to keep: the connection drops, as IIS resets it. Nobody is sent the status, but the
            // host's middleware sees it, and a cache keeps a 200
            broken = true;
            response.StatusCode = 499;
            context.Abort();
            return;
        }

        // the response ends in order, rather than in Kestrel's abort, which would drop what is still on its way. The
        // connection stays in step, which is what the close protects under IIS: Kestrel reads what is left of the request's
        // body before it takes another request
        closing = true;
#if NET
        // Kestrel 10 then closes the connection, though not one over HTTP/2 or HTTP/3, which other requests share;
        // Kestrel 2.3 can't once the head has gone out
        if (HttpProtocol.IsHttp11(context.Request.Protocol) || HttpProtocol.IsHttp10(context.Request.Protocol))
            context.Features.Get<IConnectionLifetimeNotificationFeature>()?.RequestClose();
#endif
    }

    async Task WriteBodyAsync(ResponseChunk chunk)
    {
        for (var offset = 0; offset < chunk.BodyLength && left != 0; offset += PieceSize)
            await WritePieceAsync(chunk, chunk.Body!, offset, Math.Min(chunk.BodyLength - offset, PieceSize));
    }

    /// <summary>
    /// Reads the file as it goes, synchronously, as ASP.NET's side opened it: an asynchronous handle would belong to the
    /// runtime that opened it.
    /// </summary>
    async Task WriteFileAsync(ResponseChunk chunk)
    {
        var piece = ArrayPool<byte>.Shared.Rent(PieceSize);
        try
        {
            using var file = new FileStream(chunk.File!, FileAccess.Read, 1);
            file.Seek(chunk.FileOffset, SeekOrigin.Begin);
            for (var rest = chunk.FileLength; rest > 0 && left != 0;)
            {
                int count;
                try
                {
                    count = file.Read(piece, 0, (int)Math.Min(rest, PieceSize));
                }
                catch (IOException e)
                {
                    // which from the server would say that the client has gone
                    throw new InvalidOperationException("Reading a file that ASP.NET sends failed.", e);
                }

                if (count == 0)
                    throw new InvalidOperationException($"A file that ASP.NET sends has become shorter: it ended {rest} bytes early.");

                await WritePieceAsync(chunk, piece, 0, count);
                rest -= count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(piece);
        }
    }

    /// <summary>
    /// Writes one piece of the body, as far as the head allows.
    /// </summary>
    async Task WritePieceAsync(ResponseChunk chunk, byte[] piece, int offset, int count)
    {
        // what is left goes nowhere
        state.Aborted.ThrowIfCancellationRequested();

        var allowed = (int)Math.Min(count, left ?? count);
        left -= allowed;
#if !NET
        if (framing)
        {
            var size = Encoding.ASCII.GetBytes(allowed.ToString("X") + "\r\n");
            await response.Body.WriteAsync(size, 0, size.Length);
        }
#endif
        await response.Body.WriteAsync(piece, offset, allowed);
#if !NET
        if (framing)
            await response.Body.WriteAsync(LineEnd, 0, LineEnd.Length);
#endif

        // Kestrel takes without a word what is written once the client has gone, and cancels its tokens only later, on the
        // thread pool, while ASP.NET would be given room and go on as if all had gone out. A flush of its writer says so at
        // once; Kestrel 2.3's says nothing, but fields of its own do, which its transport and HTTP layer set before they drop
        // anything, or let a write that waited go on. Not once the response is whole, though: a client may well leave then
#if NET
        if (left != 0 && ServerStream.IsResponseWriter(context)
            && await response.BodyWriter.FlushAsync() is { IsCompleted: true } or { IsCanceled: true })
#else
        if (left != 0 && state.ServerTakesNoMore)
#endif
        {
            throw new OperationCanceledException("The client has gone: the server takes no more of the response.");
        }

        state.OnWritten(chunk, count);
    }

    /// <summary>
    /// Applies ASP.NET's status and headers to the response, dropping any header Kestrel refuses. Returns whether the
    /// response cannot have a body: one to HEAD, or a 1xx, 204, 205 or 304. Kestrel refuses ASP.NET's framing on such a
    /// response, so it goes without <c>Transfer-Encoding</c>. HEAD and 304 keep <c>Content-Length</c>, the length a GET
    /// would have; a 205 says 0, which Kestrel 2.3 would not add; 1xx and 204 have none.
    /// </summary>
    bool ApplyHead(ResponseChunk chunk)
    {
        var status = chunk.StatusCode;
        response.StatusCode = status;
        if (chunk.Reason != null)
            context.Features.Get<IHttpResponseFeature>()!.ReasonPhrase = chunk.Reason;

        var lengthless = status < 200 || status == 204 || status == 205;
        var bodiless = lengthless || status == 304 || HttpMethods.IsHead(context.Request.Method);
        if (status == 205)
            response.ContentLength = 0;

        // alternating names and values; Append, as ASP.NET sends one Set-Cookie per cookie
        var headers = chunk.Headers!;
        for (var i = 0; i + 1 < headers.Length; i += 2)
        {
            var name = headers[i];
            if (bodiless && string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                continue;
            if (lengthless && string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;

#if NET
            var value = headers[i + 1];
#else
            // Kestrel 2.3 refuses a tab, where a field value reads a space the same
            var value = headers[i + 1].Replace('\t', ' ');
#endif

            try
            {
                response.Headers.Append(name, value);
            }
            catch (InvalidOperationException e)
            {
                // Kestrel checks a value before it stores it, so the rest of the response stands. The value, which may be
                // a secret, stays out of the log: Kestrel's message names only the character, or a bad Content-Length
                logger.LogWarning("Dropped the {Header} header, which Kestrel refused, from the response to {Path}: {Reason}", name, context.Request.Path, e.Message);
            }
        }

        return bodiless;
    }

    /// <summary>
    /// Whether the last transfer coding is chunked, as Kestrel reads <c>Transfer-Encoding</c>; Kestrel then leaves the
    /// chunks, the last included, to the application.
    /// </summary>
    static bool IsChunked(string? transferEncoding)
    {
        var last = transferEncoding?.Substring(transferEncoding.LastIndexOf(',') + 1);
        return string.Equals(last?.Trim(), "chunked", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Ends a response that cannot be finished, so that nobody takes it for a whole one: as a 500 if nothing has gone out yet,
    /// otherwise by aborting the connection, which also tells ASP.NET the client has gone. Throws nothing.
    /// </summary>
    void Fail(Exception e)
    {
        try
        {
            if (state.Aborted.IsCancellationRequested || e is IOException or OperationCanceledException)
            {
                // the client has gone, most likely
                logger.LogDebug(e, "The response to {Path} was cut short.", context.Request.Path);
            }
            else if (!response.HasStarted)
            {
                response.Headers.Clear();
                context.Features.Get<IHttpResponseFeature>()!.ReasonPhrase = null;
                response.StatusCode = StatusCodes.Status500InternalServerError;
                logger.LogError(e, "Writing ASP.NET's response to {Path} failed; it is answered with 500.", context.Request.Path);
                return;
            }
            else
            {
                logger.LogWarning(e, "Writing ASP.NET's response to {Path} failed after it had started; the connection is aborted.", context.Request.Path);
            }
        }
        catch
        {
            // a response that can no longer be reset, or a logger that throws: cut short all the same
        }

        cut = e;
#if NET
        // there may still be an answer: see ThrowIfCut
        if (!response.HasStarted)
            return;
#endif
        context.Abort();
    }

}
