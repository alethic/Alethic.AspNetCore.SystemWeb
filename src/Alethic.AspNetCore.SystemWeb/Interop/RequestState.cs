using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading.Channels;

using Microsoft.AspNetCore.Http;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// One request in flight. The .NET Framework side knows it by its <see cref="Id"/>, a GC handle. Flushes arrive on
/// whichever thread ASP.NET runs the request on, and queue for the middleware to write to Kestrel asynchronously.
/// </summary>
sealed class RequestState
{

    readonly GCHandle handle;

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

    public bool IsClientConnected => !Context.RequestAborted.IsCancellationRequested;

    public void Abort() => Context.Abort();

    public unsafe void OnFlush(int statusCode, char* reason, int reasonLength, char* headers, int headersLength, byte* body, int bodyLength, bool end)
    {
        var chunk = new ResponseChunk() { End = end };
        if (statusCode != 0)
        {
            chunk.StatusCode = statusCode;
            chunk.Reason = reasonLength > 0 ? new ReadOnlySpan<char>(reason, reasonLength).ToString() : null;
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

        if (end)
            writer.TryComplete();
    }

    /// <summary>
    /// Reads <c>name\0value\0</c> pairs straight out of the .NET Framework side's memory into alternating names and
    /// values.
    /// </summary>
    static string[] ReadHeaders(ReadOnlySpan<char> headers)
    {
        var count = 0;
        foreach (var c in headers)
            if (c == '\0')
                count++;

        var result = new string[count];
        for (var i = 0; i < count; i++)
        {
            var end = headers.IndexOf('\0');
            result[i] = headers.Slice(0, end).ToString();
            headers = headers.Slice(end + 1);
        }

        return result;
    }

    /// <summary>
    /// Only once the request has ended, or was never accepted: the .NET Framework side must not hold the ID after.
    /// </summary>
    public void Free() => handle.Free();

}
