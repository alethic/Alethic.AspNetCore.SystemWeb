using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Features.Authentication;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// Lays a request out in the binary form the .NET Framework side's <c>NativeRequestReader</c> reads. Layout,
/// little-endian: an <c>int</c> for that side to set, see <see cref="IsTaken"/>; <c>int</c> string count, and <c>int</c> how
/// many of them the headers have; each string as <c>int</c> length in chars then UTF-16 chars (method, path, query string,
/// raw URL, protocol, local address, remote address, then header name and value pairs, then those of server variables);
/// <c>int</c> local port, remote port and is-HTTPS; <c>long</c> handle to the access token of the Windows account that
/// signed in, 0 if none did; <c>int</c> length of the client's certificate, -1 for none, then that; the request's values,
/// a block in the layout <see cref="NativeValueKind"/> describes, its count 0 for none; <c>int</c> length of the first part
/// of the body, -1 for a request without one; <c>int</c> whether that is all of it; <c>long</c> length of it all, -1 if not
/// known; then that first part.
/// </summary>
/// <remarks>
/// The handle is the host's own, which the .NET Framework side duplicates before the call returns that hands it the request.
/// It goes as a number, so it is held on to until then: the request may wait for an AppDomain or a thread, and whoever set
/// the request's user may let go of that meanwhile, which would close the handle, and another could have its number.
/// </remarks>
static class RequestWriter
{

    const int FixedStrings = 7;

    /// <summary>
    /// The headers that tell an application what a proxy in front of it was asked for, and by whom.
    /// </summary>
    static readonly string[] ForwardedHeaders = ["X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Forwarded-Prefix"];

    /// <summary>
    /// Writes the request, with what has been read of its body, into a buffer rented from the shared pool, which the
    /// caller returns. Returns with it the handle to the signed-in account's token that it holds on to, if there is one,
    /// which the caller lets go of with <see cref="SafeHandle.DangerousRelease"/> once the call that hands the request over
    /// has returned. Throws <see cref="ObjectDisposedException"/> if whoever signed the account in has already let go of it.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="path">The path to give ASP.NET: the application's virtual path and the rest, decoded and canonical.</param>
    /// <param name="body">The request's body, if it has one: what was read of it ahead goes along.</param>
    /// <param name="rawUrl">The raw URL to give it, or <c>null</c> for the path and the query.</param>
    /// <param name="prefix">
    /// The path the browser has the application at, canonical and escaped, for a request to give it as a proxy would, with
    /// <see cref="ForwardedHeaders"/> of the host's own; or <c>null</c> for one to give it with the headers it came with.
    /// </param>
    /// <param name="values">The request's values, as <see cref="ValueWriter"/> wrote them, or <c>null</c> for none.</param>
    public static (byte[] Buffer, int Length, SafeHandle? Token) Write(HttpContext context, string path, RequestBody? body, string? rawUrl = null, string? prefix = null, byte[]? values = null)
    {
        var user = GetUser(context);
        var token = user?.AccessToken;
        var held = false;
        token?.DangerousAddRef(ref held);
        try
        {
            var (buffer, length) = LayOut(context, path, body, rawUrl, prefix, values, user, held ? token!.DangerousGetHandle().ToInt64() : 0);
            return (buffer, length, held ? token : null);
        }
        catch
        {
            if (held)
                token!.DangerousRelease();

            throw;
        }
    }

    /// <summary>
    /// Writes the request as <see cref="Write"/> does, with <paramref name="token"/> as the handle to the account's token.
    /// </summary>
    static (byte[] Buffer, int Length) LayOut(HttpContext context, string path, RequestBody? body, string? rawUrl, string? prefix, byte[]? values, WindowsIdentity? user, long token)
    {
        var request = context.Request;

        // ASP.NET gets the body's own length, if it is known, and not what the request says in place of it: nothing, for a
        // chunked one say, or the length it had before middleware decompressed it
        var bodyLength = body?.Length ?? -1;
        var changeLength = body != null && (request.ContentLength ?? -1) != bodyLength;

        var strings = new List<string>(FixedStrings + request.Headers.Count * 2 + 10)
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
            if (changeLength && string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;
            if (body is { IsAllAhead: true } && string.Equals(header.Key, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                continue;

            // the application is to trust the host's, and in ASP.NET's server variables an underscore is a dash
            if (prefix != null && ForwardedHeaders.Contains(header.Key.Replace('_', '-'), StringComparer.OrdinalIgnoreCase))
                continue;

            strings.Add(header.Key);
            strings.Add(header.Value.ToString());
        }

        if (changeLength && bodyLength >= 0)
        {
            strings.Add("Content-Length");
            strings.Add(bodyLength.ToString(CultureInfo.InvariantCulture));
        }

        if (prefix != null)
        {
            strings.AddRange(["X-Forwarded-For", FormatAddress(context.Connection.RemoteIpAddress), "X-Forwarded-Proto", request.Scheme, "X-Forwarded-Prefix", prefix]);

            // which a client of HTTP/1.0 need not send
            if (request.Host.HasValue)
                strings.AddRange(["X-Forwarded-Host", request.Headers["Host"].ToString()]);
        }

        var headerStrings = strings.Count - FixedStrings;
        ServerVariables.AddTo(strings, context, user);
        var certificate = GetClientCertificate(context)?.RawData;

        var length = 4 + 8 + strings.Sum(s => 4 + s.Length * 2) + 12 + 8 + 4 + (certificate?.Length ?? 0) + (values?.Length ?? 4) + 16 + (body?.AheadLength ?? 0);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        var span = buffer.AsSpan(0, length);
        var offset = 0;

        void WriteInt(Span<byte> s, int value)
        {
            BinaryPrimitives.WriteInt32LittleEndian(s.Slice(offset), value);
            offset += 4;
        }

        void WriteLong(Span<byte> s, long value)
        {
            BinaryPrimitives.WriteInt64LittleEndian(s.Slice(offset), value);
            offset += 8;
        }

        WriteInt(span, 0);
        WriteInt(span, strings.Count);
        WriteInt(span, headerStrings);
        foreach (var s in strings)
        {
            WriteInt(span, s.Length);
            MemoryMarshal.AsBytes(s.AsSpan()).CopyTo(span.Slice(offset));
            offset += s.Length * 2;
        }

        WriteInt(span, context.Connection.LocalPort);
        WriteInt(span, context.Connection.RemotePort);
        WriteInt(span, request.IsHttps ? 1 : 0);

        WriteLong(span, token);
        WriteInt(span, certificate?.Length ?? -1);
        certificate?.CopyTo(span.Slice(offset));
        offset += certificate?.Length ?? 0;

        if (values == null)
        {
            WriteInt(span, 0);
        }
        else
        {
            values.CopyTo(span.Slice(offset));
            offset += values.Length;
        }

        WriteInt(span, body?.AheadLength ?? -1);
        WriteInt(span, body?.IsAllAhead == false ? 0 : 1);
        WriteLong(span, body == null ? 0 : bodyLength);
        body?.TakeAhead(span.Slice(offset));

        return (buffer, length);
    }

    /// <summary>
    /// The Windows account that signed in, if one did, with the host's Negotiate authentication say. One the host knows its
    /// users by otherwise is nobody to ASP.NET's Windows authentication.
    /// </summary>
    static WindowsIdentity? GetUser(HttpContext context)
    {
        // the feature, as the context would make up a user where there is none
        var user = context.Features.Get<IHttpAuthenticationFeature>()?.User;
        return user?.Identities.OfType<WindowsIdentity>().FirstOrDefault(identity => identity.IsAuthenticated);
    }

    /// <summary>
    /// The client's certificate, if the server has one of it.
    /// </summary>
    static X509Certificate2? GetClientCertificate(HttpContext context)
    {
        // the feature, as the context would make one up where there is no TLS
        var tls = context.Features.Get<ITlsConnectionFeature>();
#if !NET
        // HTTP.sys's server on .NET Framework asks the client as soon as somebody looks, for every request anew, and a browser
        // then asks its user. That is for the host to want, which sets a feature that has the certificate
        if (tls?.GetType().Namespace == "Microsoft.AspNetCore.Server.HttpSys")
            return null;
#endif
        return tls?.ClientCertificate;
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
