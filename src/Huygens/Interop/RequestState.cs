using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading.Channels;

using Microsoft.AspNetCore.Http;

namespace Huygens.Interop
{

    /// <summary>
    /// What ASP.NET produced at one flush, copied out of the .NET Framework side's memory.
    /// </summary>
    sealed class ResponseChunk
    {

        public int StatusCode;
        public string? Reason;
        public string[]? Headers;
        public byte[]? Body;
        public int BodyLength;
        public bool End;

    }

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
                chunk.Reason = reasonLength > 0 ? new string(reason, 0, reasonLength) : null;
                chunk.Headers = headersLength > 0 ? new string(headers, 0, headersLength).Split('\0') : [];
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
        /// Only once the request has ended, or was never accepted: the .NET Framework side must not hold the ID after.
        /// </summary>
        public void Free() => handle.Free();

    }

}
