using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;

using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

#if !NET
using System.Reflection;

using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http;
#endif

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// One request in flight. The .NET Framework side knows it by its <see cref="Id"/>, a GC handle. Parts of the response, and a
/// close, arrive on whichever thread ASP.NET runs the request on, and queue for a <see cref="ResponseWriter"/> to write to
/// the server asynchronously. Nothing here waits for that: with much in the queue, ASP.NET is told to wait, on its side.
/// Nor does anything touch the <see cref="HttpContext"/>, which is for one thread at a time: the writer's.
/// </summary>
sealed class RequestState
{

    /// <summary>
    /// How many bytes may wait to be written before ASP.NET should wait too, which it does until half of them are left.
    /// </summary>
    const int Full = 256 * 1024;

#if !NET
    // Kestrel 2.3's own, set once the connection's input or output has completed, or the request is aborted, before its
    // tokens are cancelled: see ServerTakesNoMore
    static readonly FieldInfo? ioCompleted = typeof(HttpProtocol).GetField("_ioCompleted", BindingFlags.Instance | BindingFlags.NonPublic);
#endif

    readonly GCHandle handle;
    readonly IHttpRequestLifetimeFeature lifetime;
    readonly CancellationToken aborted;
    readonly CancellationToken disconnected;
    volatile bool closed;
    volatile bool failed;

    // guards the fields below it
    readonly object queueLock = new object();
    long queuedBytes;
    int queuedFiles;
    bool roomAwaited;
    EventWaitHandle? room;

    /// <param name="context">The request's context.</param>
    /// <param name="body">The request's body, if it has one.</param>
    public RequestState(HttpContext context, RequestBody? body = null)
    {
        Context = context;
        Body = body;
        aborted = context.RequestAborted;
        lifetime = context.Features.Get<IHttpRequestLifetimeFeature>()!; // which asking for that puts there, if need be
        disconnected = context.Features.Get<IConnectionLifetimeFeature>()?.ConnectionClosed ?? CancellationToken.None;
        handle = GCHandle.Alloc(this);
    }

    public static RequestState FromId(long id) => (RequestState)GCHandle.FromIntPtr(new IntPtr(id)).Target!;

    /// <summary>
    /// The request's context, for the thread that writes the response.
    /// </summary>
    public HttpContext Context { get; }

    /// <summary>
    /// The request's body, or <c>null</c> for none.
    /// </summary>
    public RequestBody? Body { get; }

    public long Id => (long)GCHandle.ToIntPtr(handle);

    /// <summary>
    /// What is still to be written, in order. Whoever takes a part from it calls <see cref="OnTaken"/> when done with it.
    /// </summary>
    public Channel<ResponseChunk> Chunks { get; } = Channel.CreateUnbounded<ResponseChunk>(new UnboundedChannelOptions() { SingleReader = true });

    /// <summary>
    /// Cancelled once the client has gone, or once the host has given the request up: middleware that limits the time a request
    /// may take puts a token of its own there. Either way ASP.NET takes the client for gone, and nothing more is written.
    /// </summary>
    public CancellationToken Aborted => aborted;

    /// <summary>
    /// False once <see cref="Aborted"/> is cancelled, and as soon as ASP.NET has closed the connection or its response has
    /// failed, or the server takes no more of it, whatever there still is to write. Once a response is as long as its
    /// <c>Content-Length</c> says, Kestrel cancels nothing any more, though ASP.NET may be at work for the client still: so
    /// the connection counts as well.
    /// </summary>
    public bool IsClientConnected =>
        !closed && !failed && !aborted.IsCancellationRequested && !disconnected.IsCancellationRequested && !ServerTakesNoMore;

#if NET
    /// <summary>
    /// Whether the server takes no more of the response, though its tokens may not say so yet: on .NET 10 a flush of Kestrel's
    /// writer tells the <see cref="ResponseWriter"/> instead.
    /// </summary>
    public bool ServerTakesNoMore => false;
#else
    /// <summary>
    /// Whether the server takes no more of the response, though its tokens may not say so yet. Kestrel 2.3 takes without a word
    /// what is written once the client has gone, and cancels its tokens only later, on the thread pool, in turn with all else
    /// that waits there: meanwhile only a field of its own says so. Without that field, on another server or another version
    /// of Kestrel, only the tokens tell. Throws nothing.
    /// </summary>
    public bool ServerTakesNoMore => lifetime is HttpProtocol protocol && ioCompleted?.GetValue(protocol) is 1;
#endif

    /// <summary>
    /// Writing the response has failed, or the server takes no more of it: ASP.NET takes the client for gone from here on.
    /// Called before what was being written is taken, which gives ASP.NET room to go on, as Kestrel cancels its tokens only
    /// later, on the thread pool.
    /// </summary>
    public void OnWriteFailed() => failed = true;

    /// <summary>
    /// ASP.NET's <c>Response.Close()</c>, queued behind the flushes before it, which are still to be written. The
    /// <see cref="ResponseWriter"/> decides what the close does to the response.
    /// </summary>
    public void Close()
    {
        closed = true;
        try
        {
            // refused only once the request has ended, when there is nothing left to close
            Chunks.Writer.TryWrite(new ResponseChunk() { Close = true });
        }
        catch
        {
            // a close that never gets there would leave a response that ASP.NET frames itself without its end
            Abort();
            throw;
        }
    }

    /// <summary>
    /// Takes one part of the response: see <see cref="NativeBridgeTable.Flush"/>. Whatever fails, the end of the request
    /// still ends the queue, and a response that misses something is aborted, never left to look whole.
    /// </summary>
    public unsafe int OnFlush(NativeFlush* flush)
    {
        ResponseChunk? chunk = null;
        var queued = false;
        try
        {
            chunk = new ResponseChunk();
            Read(flush, chunk);
            chunk.Remaining = chunk.BodyLength + chunk.FileLength;
            lock (queueLock)
            {
                queued = Chunks.Writer.TryWrite(chunk);
                if (queued)
                {
                    queuedBytes += chunk.Remaining;
                    if (chunk.File != null)
                        queuedFiles++;
                }

                if (!queued || !IsClientConnected)
                    return NativeBridgeTable.ClientGone;

                // a file too: ASP.NET may change or delete it once its flush returns, as applications do with temporary ones
                if (flush->Room == IntPtr.Zero || (queuedBytes <= Full && queuedFiles == 0))
                    return NativeBridgeTable.GoOn;

                room ??= HandleDuplicate.OfEvent(flush->Room);
                room.Reset();
                roomAwaited = true;
                return NativeBridgeTable.Wait;
            }
        }
        catch
        {
            Abort();
            throw;
        }
        finally
        {
            if (!queued)
                chunk?.Dispose();

            if (flush->End != 0)
                End();
        }
    }

    /// <summary>
    /// ASP.NET has ended the request: the queue ends with what is in it.
    /// </summary>
    void End()
    {
        try
        {
            // first, as once the queue has ended the middleware takes the body back
            Body?.Leave();
        }
        finally
        {
            Chunks.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Copies a part of the response out of the .NET Framework side's memory.
    /// </summary>
    static unsafe void Read(NativeFlush* flush, ResponseChunk chunk)
    {
        chunk.End = flush->End != 0;
        if (flush->StatusCode < 0)
        {
            chunk.Failed = true;
            return;
        }

        if (flush->StatusCode != 0)
        {
            chunk.StatusCode = flush->StatusCode;
            if (flush->ReasonLength > 0)
            {
                var phrase = new ReadOnlySpan<char>(flush->Reason, flush->ReasonLength);
                if (IsReasonPhrase(phrase))
                    chunk.Reason = phrase.ToString();
            }

            chunk.Headers = ReadHeaders(new ReadOnlySpan<char>(flush->Headers, flush->HeadersLength));
        }

        if (flush->BodyLength > 0)
        {
            chunk.Body = ArrayPool<byte>.Shared.Rent(flush->BodyLength);
            chunk.BodyLength = flush->BodyLength;
            new ReadOnlySpan<byte>(flush->Body, flush->BodyLength).CopyTo(chunk.Body);
        }

        if (flush->File != IntPtr.Zero)
        {
            chunk.File = HandleDuplicate.OfFile(flush->File);
            chunk.FileOffset = flush->FileOffset;
            chunk.FileLength = flush->FileLength;
        }
    }

    /// <summary>
    /// Some of <paramref name="chunk"/> has been written: ASP.NET may go on once enough has.
    /// </summary>
    public void OnWritten(ResponseChunk chunk, int bytes)
    {
        lock (queueLock)
        {
            chunk.Remaining -= bytes;
            queuedBytes -= bytes;
            SetRoom();
        }
    }

    /// <summary>
    /// <paramref name="chunk"/> has been dealt with, written or not.
    /// </summary>
    public void OnTaken(ResponseChunk chunk)
    {
        chunk.Dispose();
        lock (queueLock)
        {
            queuedBytes -= chunk.Remaining;
            chunk.Remaining = 0;
            if (chunk.File != null)
                queuedFiles--;

            SetRoom();
        }
    }

    void SetRoom()
    {
        if (roomAwaited && queuedBytes <= Full / 2 && queuedFiles == 0)
        {
            roomAwaited = false;
            room!.Set();
        }
    }

    /// <summary>
    /// Ends a response that cannot be completed by aborting the connection, so that the client never takes it for a
    /// whole one; ASP.NET takes the client for gone from here on.
    /// </summary>
    void Abort()
    {
        closed = true;
        lifetime.Abort();
    }

    /// <summary>
    /// Whether ASP.NET's status description can be the reason phrase: tabs, spaces and visible ASCII, RFC 9112's
    /// reason-phrase without obs-text. Kestrel 2.3 and 10 write the phrase as given, so a CR or LF would split the
    /// response; without one, Kestrel writes the standard phrase for the status.
    /// </summary>
    static bool IsReasonPhrase(ReadOnlySpan<char> phrase)
    {
        foreach (var c in phrase)
            if (c != '\t' && (c < ' ' || c > '~'))
                return false;

        return true;
    }

    /// <summary>
    /// Reads the header block straight out of the .NET Framework side's memory into alternating names and values.
    /// Each string is its length in chars as two chars, high half first, then its chars.
    /// </summary>
    static string[] ReadHeaders(ReadOnlySpan<char> headers)
    {
        var result = new List<string>();
        while (!headers.IsEmpty)
        {
            var length = headers.Length >= 2 ? (headers[0] << 16) | headers[1] : -1;
            if (length < 0 || length > headers.Length - 2)
                throw new InvalidOperationException("The response headers from ASP.NET are malformed.");

            result.Add(headers.Slice(2, length).ToString());
            headers = headers.Slice(2 + length);
        }

        if (result.Count % 2 != 0)
            throw new InvalidOperationException("The response headers from ASP.NET are malformed.");

        return result.ToArray();
    }

    /// <summary>
    /// Only once the request has ended, or was never accepted: the .NET Framework side must not hold the ID after.
    /// </summary>
    public void Free()
    {
        handle.Free();
        room?.Dispose();
    }

}
