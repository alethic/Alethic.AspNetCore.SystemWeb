using System;
using System.Runtime.InteropServices;

namespace Alethic.AspNetCore.SystemWeb.Shim.Interop;

/// <summary>
/// Reads a request the host wrote into native memory. Layout, little-endian: an <c>int</c>, which <see cref="Take"/> sets;
/// <c>int</c> string count; each string as <c>int</c> length in chars then UTF-16 chars (method, path, query string, raw URL,
/// protocol, local address, remote address, then header name and value pairs); <c>int</c> local port, remote port and
/// is-HTTPS; <c>int</c> length of the first part of the body, -1 for a request without one; <c>int</c> whether that is all of
/// it; <c>long</c> length of it all, -1 if not known; then that first part. The host's <c>RequestWriter</c> writes it.
/// </summary>
static unsafe class NativeRequestReader
{

    const int FixedStrings = 7;

    /// <summary>
    /// Tells the host that its request has been taken over, and will end, whatever comes of the call that hands it over: an
    /// application may have the thread aborted at any time, and such an abort could come as the call returns.
    /// </summary>
    public static void Take(byte* p) => *(int*)p = 1;

    public static SystemWebRequest Read(byte* p, int length)
    {
        var offset = 4;

        int ReadInt()
        {
            if (offset + 4 > length)
                throw new InvalidOperationException("Request ended early.");

            var value = *(int*)(p + offset);
            offset += 4;
            return value;
        }

        long ReadLong()
        {
            var low = (uint)ReadInt();
            return ((long)ReadInt() << 32) | low;
        }

        var count = ReadInt();
        if (count < FixedStrings || (count - FixedStrings) % 2 != 0)
            throw new InvalidOperationException($"Request has {count} strings.");

        var strings = new string[count];
        for (var i = 0; i < count; i++)
        {
            var chars = ReadInt();
            if (chars < 0 || offset + chars * 2 > length)
                throw new InvalidOperationException("Request ended early.");

            strings[i] = new string((char*)(p + offset), 0, chars);
            offset += chars * 2;
        }

        var headerCount = (count - FixedStrings) / 2;
        var names = new string[headerCount];
        var values = new string[headerCount];
        for (var i = 0; i < headerCount; i++)
        {
            names[i] = strings[FixedStrings + i * 2];
            values[i] = strings[FixedStrings + i * 2 + 1];
        }

        var request = new SystemWebRequest()
        {
            Method = strings[0],
            Path = strings[1],
            QueryString = strings[2],
            RawUrl = strings[3],
            Protocol = strings[4],
            LocalAddress = strings[5],
            RemoteAddress = strings[6],
            HeaderNames = names,
            HeaderValues = values,
            LocalPort = ReadInt(),
            RemotePort = ReadInt(),
            IsHttps = ReadInt() != 0,
        };

        var bodyLength = ReadInt();
        request.IsBodyWhole = ReadInt() != 0;
        request.BodyLength = ReadLong();
        if (bodyLength >= 0)
        {
            if (offset + bodyLength > length)
                throw new InvalidOperationException("Request ended early.");

            request.Body = new byte[bodyLength];
            Marshal.Copy((IntPtr)(p + offset), request.Body, 0, bodyLength);
            offset += bodyLength;
        }

        if (offset != length)
            throw new InvalidOperationException($"Request was {length} bytes; read {offset}.");

        return request;
    }

}
