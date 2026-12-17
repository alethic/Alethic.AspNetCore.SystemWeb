using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Sends one request with its target exactly as written, and reads the response as it came.
/// <see cref="System.Net.Http.HttpClient"/> can't send every target (<see cref="Uri"/> reads <c>//example/x</c> as a URL
/// on another host), and reads leniently what a server should never send.
/// </summary>
static class RawHttp
{

    /// <summary>
    /// Sends <c>GET</c> for <paramref name="target"/> with <c>Connection: close</c>, and reads the response to its end.
    /// </summary>
    public static Task<Response> GetAsync(Uri address, string target) => SendAsync(address, "GET", target);

    /// <summary>
    /// Sends <paramref name="method"/> for <paramref name="target"/> with <c>Connection: close</c>, and
    /// <paramref name="form"/> as a URL-encoded form if one is given, and reads the response to its end. The body of a
    /// response to <c>HEAD</c> is whatever followed its head, unframed or not.
    /// </summary>
    public static async Task<Response> SendAsync(Uri address, string method, string target, string? form = null)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(address.Host, address.Port);
        using var stream = client.GetStream();

        var head = $"{method} {target} HTTP/1.1\r\nHost: {address.Authority}\r\nConnection: close\r\n";
        if (form != null)
            head += $"Content-Type: application/x-www-form-urlencoded\r\nContent-Length: {Encoding.ASCII.GetByteCount(form)}\r\n";

        var request = Encoding.ASCII.GetBytes(head + "\r\n" + form);
        await stream.WriteAsync(request, 0, request.Length);

        // the server closes the connection once the response is sent
        using var received = new MemoryStream();
        var read = stream.CopyToAsync(received);
        if (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(30))) != read)
            throw new TimeoutException($"No complete response to {target} within 30 seconds.");

        await read;
        return Parse(received.ToArray(), method == "HEAD");
    }

    static Response Parse(byte[] data, bool head)
    {
        var end = IndexOf(data, 0, "\r\n\r\n");
        if (end < 0)
            throw new InvalidDataException("The response has no complete head.");

        var lines = Encoding.ASCII.GetString(data, 0, end).Split(new[] { "\r\n" }, StringSplitOptions.None);
        var status = int.Parse(lines[0].Split(' ')[1], CultureInfo.InvariantCulture);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            var name = lines[i].Substring(0, colon);
            var value = lines[i].Substring(colon + 1).Trim();
            headers[name] = headers.TryGetValue(name, out var earlier) ? earlier + ", " + value : value;
        }

        var body = new MemoryStream();
        var offset = end + 4;
        if (!head && headers.TryGetValue("Transfer-Encoding", out var encoding) && encoding.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            while (true)
            {
                var line = IndexOf(data, offset, "\r\n");
                if (line < 0)
                    throw new InvalidDataException("The chunked body ends before its last chunk.");

                var size = int.Parse(Encoding.ASCII.GetString(data, offset, line - offset).Split(';')[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                offset = line + 2;
                if (size == 0)
                    break;

                body.Write(data, offset, size);
                offset += size + 2;
            }
        }
        else
        {
            body.Write(data, offset, data.Length - offset);
        }

        return new Response(lines[0], status, headers, body.ToArray());
    }

    static int IndexOf(byte[] data, int start, string text)
    {
        for (var i = start; i + text.Length <= data.Length; i++)
        {
            var matched = 0;
            while (matched < text.Length && data[i + matched] == text[matched])
                matched++;

            if (matched == text.Length)
                return i;
        }

        return -1;
    }

    /// <summary>
    /// A response: its status, its headers and its body, unframed if it came chunked.
    /// </summary>
    public sealed class Response
    {

        public Response(string statusLine, int status, IReadOnlyDictionary<string, string> headers, byte[] body)
        {
            StatusLine = statusLine;
            Status = status;
            Headers = headers;
            Body = body;
        }

        /// <summary>
        /// The status line as sent, reason phrase included.
        /// </summary>
        public string StatusLine { get; }

        public int Status { get; }

        /// <summary>
        /// The headers by name, ignoring case; a repeated header's values are joined with commas.
        /// </summary>
        public IReadOnlyDictionary<string, string> Headers { get; }

        public byte[] Body { get; }

    }

}
