using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Huygens.Interop
{

    /// <summary>
    /// Lays a request out in the binary form the .NET Framework side's <c>NativeRequestReader</c> reads. Layout,
    /// little-endian: <c>int</c> string count; each string as <c>int</c> length in chars then UTF-16 chars (method, path,
    /// query string, raw URL, protocol, local address, remote address, then header name and value pairs); <c>int</c>
    /// local port, remote port and is-HTTPS; <c>int</c> body length (-1 for none) then the body.
    /// </summary>
    static class RequestWriter
    {

        /// <summary>
        /// Reads the whole request body, and writes the request into a buffer rented from the shared pool, which the
        /// caller returns.
        /// </summary>
        /// <param name="context">The request.</param>
        /// <param name="path">The path to give ASP.NET: the application's virtual path and the rest, decoded.</param>
        public static async Task<(byte[] Buffer, int Length)> WriteAsync(HttpContext context, string path)
        {
            var request = context.Request;
            var chunked = request.Headers.ContainsKey("Transfer-Encoding");

            byte[]? body = null;
            if (request.ContentLength > 0 || chunked)
            {
                using var stream = new MemoryStream();
                await request.Body.CopyToAsync(stream);
                body = stream.ToArray();
            }

            var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
            var strings = new List<string>(7 + request.Headers.Count * 2 + 2)
            {
                request.Method,
                path,
                request.QueryString.HasValue ? request.QueryString.Value!.Substring(1) : "",
                string.IsNullOrEmpty(target) ? path + request.QueryString.Value : target!,
                request.Protocol,
                context.Connection.LocalIpAddress?.ToString() ?? "127.0.0.1",
                context.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1",
            };

            foreach (var header in request.Headers)
            {
                // the body is now fully read, so describe it to ASP.NET by its length
                if (chunked && string.Equals(header.Key, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                    continue;

                strings.Add(header.Key);
                strings.Add(header.Value.ToString());
            }

            if (chunked)
            {
                strings.Add("Content-Length");
                strings.Add((body?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
            }

            var length = 4 + strings.Sum(s => 4 + s.Length * 2) + 12 + 4 + (body?.Length ?? 0);
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            var span = buffer.AsSpan(0, length);
            var offset = 0;

            void WriteInt(Span<byte> s, int value)
            {
                BinaryPrimitives.WriteInt32LittleEndian(s.Slice(offset), value);
                offset += 4;
            }

            WriteInt(span, strings.Count);
            foreach (var s in strings)
            {
                WriteInt(span, s.Length);
                MemoryMarshal.AsBytes(s.AsSpan()).CopyTo(span.Slice(offset));
                offset += s.Length * 2;
            }

            WriteInt(span, context.Connection.LocalPort);
            WriteInt(span, context.Connection.RemotePort);
            WriteInt(span, request.IsHttps ? 1 : 0);
            WriteInt(span, body?.Length ?? -1);
            body?.CopyTo(span.Slice(offset));

            return (buffer, length);
        }

    }

}
