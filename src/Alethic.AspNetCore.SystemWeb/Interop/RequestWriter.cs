using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// Lays a request out in the binary form the .NET Framework side's <c>NativeRequestReader</c> reads. Layout,
/// little-endian: an <c>int</c> for that side to set, see <see cref="IsTaken"/>; <c>int</c> string count; each string as
/// <c>int</c> length in chars then UTF-16 chars (method, path, query string, raw URL, protocol, local address, remote
/// address, then header name and value pairs); <c>int</c> local port, remote port and is-HTTPS; <c>int</c> body length (-1
/// for none) then the body.
/// </summary>
static class RequestWriter
{

    /// <summary>
    /// The headers that tell an application what a proxy in front of it was asked for, and by whom.
    /// </summary>
    static readonly string[] ForwardedHeaders = ["X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Forwarded-Prefix"];

    /// <summary>
    /// Reads the whole request body, and writes the request into a buffer rented from the shared pool, which the
    /// caller returns.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="path">The path to give ASP.NET: the application's virtual path and the rest, decoded and canonical.</param>
    /// <param name="rawUrl">The raw URL to give it, or <c>null</c> for the path and the query.</param>
    /// <param name="prefix">
    /// The path the browser has the application at, escaped, for a request to give it as a proxy would, with
    /// <see cref="ForwardedHeaders"/> of the host's own; or <c>null</c> for one to give it with the headers it came with.
    /// </param>
    public static async Task<(byte[] Buffer, int Length)> WriteAsync(HttpContext context, string path, string? rawUrl = null, string? prefix = null)
    {
        var request = context.Request;
        var chunked = request.Headers.ContainsKey("Transfer-Encoding");
        var hasBody = request.ContentLength > 0 || chunked;
#if NET
        // HTTP/2 and HTTP/3 have no chunked coding, and a body there need not come with a length
        hasBody |= context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true;
#endif

        // the body is read whole, so one that came without a length, chunked say, goes to ASP.NET with one
        var addLength = hasBody && (chunked || request.ContentLength == null);

        byte[]? body = null;
        if (hasBody)
        {
            using var stream = new MemoryStream();
            await request.Body.CopyToAsync(stream);
            body = stream.ToArray();
        }

        var strings = new List<string>(7 + request.Headers.Count * 2 + 10)
        {
            request.Method,
            path,
            request.QueryString.HasValue ? request.QueryString.Value!.Substring(1) : "",
            rawUrl ?? path + request.QueryString.Value,
            request.Protocol,
            FormatAddress(context.Connection.LocalIpAddress),
            FormatAddress(context.Connection.RemoteIpAddress),
        };

        foreach (var header in request.Headers)
        {
            // in place of the framing it came with: a Content-Length beside a Transfer-Encoding counts for nothing
            if (addLength && string.Equals(header.Key, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                continue;
            if (addLength && string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;

            // the application is to trust the host's, and in ASP.NET's server variables an underscore is a dash
            if (prefix != null && ForwardedHeaders.Contains(header.Key.Replace('_', '-'), StringComparer.OrdinalIgnoreCase))
                continue;

            strings.Add(header.Key);
            strings.Add(header.Value.ToString());
        }

        if (addLength)
        {
            strings.Add("Content-Length");
            strings.Add((body?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
        }

        if (prefix != null)
        {
            strings.AddRange(["X-Forwarded-For", FormatAddress(context.Connection.RemoteIpAddress), "X-Forwarded-Proto", request.Scheme, "X-Forwarded-Prefix", prefix]);

            // which a client of HTTP/1.0 need not send
            if (request.Host.HasValue)
                strings.AddRange(["X-Forwarded-Host", request.Headers["Host"].ToString()]);
        }

        var length = 4 + 4 + strings.Sum(s => 4 + s.Length * 2) + 12 + 4 + (body?.Length ?? 0);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        var span = buffer.AsSpan(0, length);
        var offset = 0;

        void WriteInt(Span<byte> s, int value)
        {
            BinaryPrimitives.WriteInt32LittleEndian(s.Slice(offset), value);
            offset += 4;
        }

        WriteInt(span, 0);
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

    /// <summary>
    /// Whether ASP.NET has got a request that was handed over in <paramref name="buffer"/>, and so sees to its end, even if the
    /// call that did that has thrown.
    /// </summary>
    public static bool IsTaken(byte[] buffer) => BinaryPrimitives.ReadInt32LittleEndian(buffer) != 0;

    /// <summary>
    /// Formats an address as IIS reports it. A dual-mode socket, which Kestrel opens for <c>*</c>, <c>+</c> or a host
    /// name other than <c>localhost</c>, sees an IPv4 client as an IPv4-mapped IPv6 address, <c>::ffff:10.0.0.5</c>; IIS
    /// reports <c>10.0.0.5</c>. The local and remote addresses go the same way, so ASP.NET's <c>IsLocal</c> can still
    /// compare them.
    /// </summary>
    static string FormatAddress(IPAddress? address) =>
        address == null ? "127.0.0.1" : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();

}
