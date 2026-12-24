using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Logging;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;

#if !NET
using Microsoft.AspNetCore.Server.HttpSys;
#endif

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What the host writes for the .NET Framework side to read, read back from the buffer, for requests no test server
/// makes on loopback.
/// </summary>
public sealed class RequestWriterTests
{

    [Fact]
    public async Task MappedAddressesReachAspNetAsIPv4()
    {
        // a dual-mode socket, which Kestrel opens for *, + or a host name other than localhost, sees an IPv4 client so
        var context = Create();
        context.Connection.LocalIpAddress = IPAddress.Parse("::ffff:10.0.0.1");
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:192.168.200.250");

        var (strings, _) = await WriteAsync(context);

        Assert.Equal("10.0.0.1", strings[5]);
        Assert.Equal("192.168.200.250", strings[6]);
    }

    [Theory]
    [InlineData("10.0.0.5", "10.0.0.5")]
    [InlineData("::1", "::1")]
    [InlineData("2001:db8::5", "2001:db8::5")]
    [InlineData(null, "127.0.0.1")]
    public async Task OtherAddressesReachAspNetAsTheyAre(string? address, string expected)
    {
        var context = Create();
        context.Connection.LocalIpAddress = address == null ? null : IPAddress.Parse(address);
        context.Connection.RemoteIpAddress = address == null ? null : IPAddress.Parse(address);

        var (strings, _) = await WriteAsync(context);

        Assert.Equal(expected, strings[5]);
        Assert.Equal(expected, strings[6]);
    }

    [Fact]
    public async Task ChunkedBodyGoesWithItsLengthAlone()
    {
        // a Content-Length beside a Transfer-Encoding counts for nothing; Kestrel's HTTP/1.1 renames it
        // X-Content-Length, but another server need not
        var data = Encoding.UTF8.GetBytes("{\"json\":true}");
        var context = Create("PUT");
        context.Request.Body = new MemoryStream(data);
        context.Request.Headers["Transfer-Encoding"] = "chunked";
        context.Request.Headers["Content-Length"] = "99";

        var (strings, body) = await WriteAsync(context);

        Assert.Equal(data, body);
        Assert.Equal(new[] { "13" }, Headers(strings, "Content-Length"));
        Assert.Empty(Headers(strings, "Transfer-Encoding"));
    }

    [Theory]
    [InlineData(1000, "13")]
    [InlineData(10, null)]
    public async Task BodyOfAnotherLengthThanItCameWithGoesWithItsOwn(int readAhead, string? contentLength)
    {
        // as middleware has decompressed it, say; with none if not all of it has come yet
        var data = Encoding.UTF8.GetBytes("{\"json\":true}");
        var context = Create("PUT");
        context.Request.Body = new MemoryStream(data);
        context.Request.ContentLength = 9;

        var (strings, body) = await WriteAsync(context, readAhead, whole: contentLength != null, contentLength == null ? -1 : 13);

        Assert.Equal(data.Take(readAhead), body);
        Assert.Equal(contentLength == null ? [] : new[] { contentLength }, Headers(strings, "Content-Length"));
    }

    [Theory]
    [InlineData(null, 5, -1)]
    [InlineData(13L, 5, 13)]
    [InlineData(13L, 0, 13)]
    [InlineData(null, 0, -1)]
    public async Task LongBodyGoesInPartWithItsHeadersAsSent(long? contentLength, int readAhead, long length)
    {
        var data = Encoding.UTF8.GetBytes("{\"json\":true}");
        var context = Create("PUT");
        context.Request.Body = new MemoryStream(data);
        context.Request.ContentLength = contentLength;
        if (contentLength == null)
            context.Request.Headers["Transfer-Encoding"] = "chunked";

        var (strings, body) = await WriteAsync(context, readAhead, whole: false, length);

        Assert.Equal(data.Take(readAhead), body);
        Assert.Equal(contentLength == null ? [] : new[] { "13" }, Headers(strings, "Content-Length"));
        Assert.Equal(contentLength == null ? new[] { "chunked" } : [], Headers(strings, "Transfer-Encoding"));
    }

#if NET
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BodyThatCanFollowIsReadWithOneLength(bool sentLength)
    {
        // HTTP/2 and HTTP/3 have no chunked coding, and a body there need not come with a length; Kestrel tells
        // whether one can follow the headers
        var data = Encoding.UTF8.GetBytes("{\"json\":true}");
        var context = Create("PUT", "HTTP/2");
        context.Request.Body = new MemoryStream(data);
        if (sentLength)
            context.Request.ContentLength = data.Length;
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetection());

        var (strings, body) = await WriteAsync(context);

        Assert.Equal(data, body);
        Assert.Equal(new[] { "13" }, Headers(strings, "Content-Length"));
    }

    sealed class BodyDetection : IHttpRequestBodyDetectionFeature
    {

        public bool CanHaveBody => true;

    }
#else
    [Fact]
    public async Task ClientIsNotAskedForACertificate()
    {
        var context = Create();
        context.Features.Set<ITlsConnectionFeature>(new AskingTlsFeature());

        await WriteAsync(context);
    }
#endif

    [Theory]
    [InlineData("www.example.com:8443")]
    [InlineData(null)] // which HTTP/1.0 allows
    public async Task ForwardedRequestHasOnlyTheHostsOwnForwardedHeaders(string? host)
    {
        var context = Create();
        context.Request.Scheme = "https";
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:192.168.200.250");
        if (host != null)
            context.Request.Host = new HostString(host);
        foreach (var name in new[] { "X-Forwarded-For", "x-forwarded-host", "X_Forwarded_Proto", "X-Forwarded-Prefix" })
            context.Request.Headers[name] = "sent";

        var (strings, _) = await WriteAsync(context, prefix: "/apps/shop");

        Assert.Equal(new[] { "192.168.200.250" }, Headers(strings, "X-Forwarded-For"));
        Assert.Equal(host == null ? [] : new[] { host }, Headers(strings, "X-Forwarded-Host"));
        Assert.Equal(new[] { "https" }, Headers(strings, "X-Forwarded-Proto"));
        Assert.Equal(new[] { "/apps/shop" }, Headers(strings, "X-Forwarded-Prefix"));
        Assert.DoesNotContain("sent", strings);
    }

    [Fact]
    public async Task OtherRequestsKeepTheForwardedHeadersTheyCameWith()
    {
        var context = Create();
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.7";

        var (strings, _) = await WriteAsync(context);

        Assert.Equal(new[] { "203.0.113.7" }, Headers(strings, "X-Forwarded-For"));
        Assert.Empty(Headers(strings, "X-Forwarded-Prefix"));
    }

    /// <summary>
    /// Between the certificate and the body, which still reads as it was.
    /// </summary>
    [Fact]
    public async Task ValuesGoBetweenTheCertificateAndTheBody()
    {
        var context = Create("POST");
        context.Request.Body = new MemoryStream(Encoding.ASCII.GetBytes("a=1"));
        context.Request.ContentLength = 3;
        var values = ValueWriter.Write([new("user", "u1")], (name, reason, inner) => new InvalidOperationException(reason, inner));

        var (_, body) = await WriteAsync(context, values: values);

        Assert.Equal("a=1", Encoding.ASCII.GetString(body!));
    }

    /// <summary>
    /// Each with its name and kind, in the order given, and one that is <c>null</c> left out.
    /// </summary>
    [Fact]
    public void ValuesAreLaidOutAsTheFrameworkSideReadsThem()
    {
        var block = ValueWriter.Write([new("a", 5), new("b", null), new("c", "xy"), new("d", (byte)7)], (name, reason, inner) => new InvalidOperationException(reason, inner));

        var expected = new MemoryStream();
        var writer = new BinaryWriter(expected, Encoding.Unicode);
        writer.Write(3);
        writer.Write(1);
        writer.Write("a".ToCharArray());
        writer.Write((int)NativeValueKind.Int32);
        writer.Write(5);
        writer.Write(1);
        writer.Write("c".ToCharArray());
        writer.Write((int)NativeValueKind.String);
        writer.Write(2);
        writer.Write("xy".ToCharArray());
        writer.Write(1);
        writer.Write("d".ToCharArray());
        writer.Write((int)NativeValueKind.Byte);
        writer.Write((byte)7);
        writer.Flush();

        Assert.Equal(expected.ToArray(), block);
    }

    static DefaultHttpContext Create(string method = "GET", string protocol = "HTTP/1.1")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Protocol = protocol;
        return context;
    }

    /// <summary>
    /// Writes the request, forwarded from <paramref name="prefix"/> if there is one, with <paramref name="values"/> if it has
    /// any, and reads back its strings and what it has of its body (<c>null</c> for none).
    /// </summary>
    static async Task<(string[] Strings, byte[]? Body)> WriteAsync(HttpContext context, int readAhead = 1000, bool whole = true, long? bodyLength = null, string? prefix = null, byte[]? values = null)
    {
        var requestBody = await RequestBody.StartAsync(context, readAhead, new RequestLog(NullLogger.Instance));
        var (buffer, length, token) = RequestWriter.Write(context, "/Echo.aspx", requestBody, prefix: prefix, values: values);
        Assert.Null(token);
        try
        {
            var offset = 0;
            int ReadInt()
            {
                var value = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset, 4));
                offset += 4;
                return value;
            }

            long ReadLong()
            {
                var value = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(offset, 8));
                offset += 8;
                return value;
            }

            // for ASP.NET's side to set
            Assert.Equal(0, ReadInt());
            var strings = new string[ReadInt()];

            // all but the seven fixed ones are the headers', as nobody has signed in here, and there is no TLS
            Assert.Equal(strings.Length - 7, ReadInt());
            for (var i = 0; i < strings.Length; i++)
            {
                var chars = ReadInt();
                strings[i] = Encoding.Unicode.GetString(buffer, offset, chars * 2);
                offset += chars * 2;
            }

            // local port, remote port and is-HTTPS
            offset += 12;

            // no account and no certificate
            Assert.Equal(0, ReadLong());
            Assert.Equal(-1, ReadInt());

            // the values as they were written, or a count of none
            var block = values ?? new byte[4];
            Assert.Equal(block, buffer.AsSpan(offset, block.Length).ToArray());
            offset += block.Length;

            var ahead = ReadInt();
            Assert.Equal(whole ? 1 : 0, ReadInt());
            Assert.Equal(bodyLength ?? Math.Max(ahead, 0), ReadLong());
            var body = ahead < 0 ? null : buffer.AsSpan(offset, ahead).ToArray();
            Assert.Equal(length, offset + Math.Max(ahead, 0));
            return (strings, body);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The values of the headers named <paramref name="name"/>, which follow the seven fixed strings as name and value
    /// pairs.
    /// </summary>
    static string[] Headers(string[] strings, string name) =>
        Enumerable.Range(0, (strings.Length - 7) / 2)
            .Where(i => string.Equals(strings[7 + i * 2], name, StringComparison.OrdinalIgnoreCase))
            .Select(i => strings[8 + i * 2])
            .ToArray();

}
