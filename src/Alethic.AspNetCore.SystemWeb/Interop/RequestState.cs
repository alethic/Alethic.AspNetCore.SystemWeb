using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Channels;

using Microsoft.AspNetCore.Http;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// One request in flight. The .NET Framework side knows it by its <see cref="Id"/>, a GC handle. Flushes, and a close,
/// arrive on whichever thread ASP.NET runs the request on, and queue for the middleware to write to Kestrel
/// asynchronously.
/// </summary>
sealed class RequestState
{

    readonly GCHandle handle;
    volatile bool closed;

    public RequestState(HttpContext context)
    {
        Context = context;
        handle = GCHandle.Alloc(this);
    }

    public static RequestState FromId(long id) => (RequestState)GCHandle.FromIntPtr(new IntPtr(id)).Target!;

    public HttpContext Context { get; }

    public long Id => (long)GCHandle.ToIntPtr(handle);

    /// <summary>
    /// Bounded, so a fast writer waits for the network. The middleware drains it on another thread, so ASP.NET
    /// running the request synchronously on the middleware's own thread cannot deadlock against it.
    /// </summary>
    public Channel<ResponseChunk> Chunks { get; } = Channel.CreateBounded<ResponseChunk>(new BoundedChannelOptions(16) { SingleReader = true, SingleWriter = true });

    /// <summary>
    /// False once the client has gone, and as soon as ASP.NET has closed the connection or its response has failed,
    /// whatever the pump has still to write.
    /// </summary>
    public bool IsClientConnected => !closed && !Context.RequestAborted.IsCancellationRequested;

    /// <summary>
    /// ASP.NET's <c>Response.Close()</c>, queued behind the flushes before it, which are still to be written. The pump
    /// decides what the close does to the response.
    /// </summary>
    public void Close()
    {
        closed = true;
        try
        {
            // waiting like a flush while the queue is full; once the request has ended there is nothing left to close
            var chunk = new ResponseChunk() { Close = true };
            var writer = Chunks.Writer;
            while (!writer.TryWrite(chunk))
                if (!writer.WaitToWriteAsync().AsTask().GetAwaiter().GetResult())
                    return;
        }
        catch
        {
            // a close the pump never sees would leave a response that ASP.NET frames itself without its end
            Abort();
            throw;
        }
    }

    /// <summary>
    /// Takes one flush. A negative <paramref name="statusCode"/> is the .NET Framework side reporting a response it
    /// could not hand over. Whatever fails, the end of the request still ends the pump, and a response that misses
    /// something is aborted, never left to look whole.
    /// </summary>
    public unsafe void OnFlush(int statusCode, char* reason, int reasonLength, char* headers, int headersLength, byte* body, int bodyLength, bool end)
    {
        ResponseChunk? chunk = null;
        try
        {
            if (statusCode < 0)
            {
                Abort();
                return;
            }

            chunk = new ResponseChunk() { End = end };
            if (statusCode != 0)
            {
                chunk.StatusCode = statusCode;
                if (reasonLength > 0)
                {
                    var phrase = new ReadOnlySpan<char>(reason, reasonLength);
                    if (IsReasonPhrase(phrase))
                        chunk.Reason = phrase.ToString();
                }

                chunk.Headers = ReadHeaders(new ReadOnlySpan<char>(headers, headersLength));
            }

            if (bodyLength > 0)
            {
                chunk.Body = ArrayPool<byte>.Shared.Rent(bodyLength);
                chunk.BodyLength = bodyLength;
                new ReadOnlySpan<byte>(body, bodyLength).CopyTo(chunk.Body);
            }

            var writer = Chunks.Writer;
            if (!writer.TryWrite(chunk))
                writer.WriteAsync(chunk).AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            // not queued, so the pump will not return its body
            if (chunk?.Body is { } rented)
                ArrayPool<byte>.Shared.Return(rented);

            Abort();
            throw;
        }
        finally
        {
            if (end)
                Chunks.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Ends a response that cannot be completed by aborting the connection, so that the client never takes it for a
    /// whole one; ASP.NET takes the client for gone from here on.
    /// </summary>
    void Abort()
    {
        closed = true;
        Context.Abort();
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
    public void Free() => handle.Free();

}
