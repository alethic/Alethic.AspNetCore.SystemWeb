using System;
using System.Runtime.InteropServices;

using Alethic.AspNetCore.SystemWeb.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim.Interop;

/// <summary>
/// Reads a request the host wrote into native memory. Layout, little-endian: an <c>int</c>, which <see cref="Take"/> sets;
/// <c>int</c> string count, and <c>int</c> how many of them the headers have; each string as <c>int</c> length in chars then
/// UTF-16 chars (method, path, query string, raw URL, protocol, local address, remote address, then header name and value
/// pairs, then those of server variables); <c>int</c> local port, remote port and is-HTTPS; <c>long</c> handle to the access
/// token of the Windows account that signed in, 0 if none did; <c>int</c> length of the client's certificate, -1 for none,
/// then that; the request's values, a block in the layout <see cref="NativeValueKind"/> describes, its count 0 for none;
/// <c>int</c> length of the first part of the body, -1 for a request without one; <c>int</c> whether that is all of it;
/// <c>long</c> length of it all, -1 if not known; then that first part. The host's <c>RequestWriter</c> writes it.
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

        byte[]? ReadBytes(int count)
        {
            if (count < 0)
                return null;
            if (offset + count > length)
                throw new InvalidOperationException("Request ended early.");

            var bytes = new byte[count];
            Marshal.Copy((IntPtr)(p + offset), bytes, 0, count);
            offset += count;
            return bytes;
        }

        var count = ReadInt();
        var headerStrings = ReadInt();
        if (headerStrings < 0 || headerStrings % 2 != 0 || count < FixedStrings + headerStrings || (count - FixedStrings) % 2 != 0)
            throw new InvalidOperationException($"Request has {count} strings, {headerStrings} of them in headers.");

        var strings = new string[count];
        for (var i = 0; i < count; i++)
        {
            var chars = ReadInt();
            if (chars < 0 || offset + chars * 2 > length)
                throw new InvalidOperationException("Request ended early.");

            strings[i] = new string((char*)(p + offset), 0, chars);
            offset += chars * 2;
        }

        var (headerNames, headerValues) = TakePairs(strings, FixedStrings, FixedStrings + headerStrings);
        var (variableNames, variableValues) = TakePairs(strings, FixedStrings + headerStrings, count);
        var request = new SystemWebRequest()
        {
            Method = strings[0],
            Path = strings[1],
            QueryString = strings[2],
            RawUrl = strings[3],
            Protocol = strings[4],
            LocalAddress = strings[5],
            RemoteAddress = strings[6],
            HeaderNames = headerNames,
            HeaderValues = headerValues,
            VariableNames = variableNames,
            VariableValues = variableValues,
            LocalPort = ReadInt(),
            RemotePort = ReadInt(),
            IsHttps = ReadInt() != 0,
            UserToken = (IntPtr)ReadLong(),
            ClientCertificate = ReadBytes(ReadInt()),
        };

        NativeValueReader.Read(p, ref offset, length, out request.ValueNames, out request.Values);
        var bodyLength = ReadInt();
        request.IsBodyWhole = ReadInt() != 0;
        request.BodyLength = ReadLong();
        request.Body = ReadBytes(bodyLength);
        if (offset != length)
            throw new InvalidOperationException($"Request was {length} bytes; read {offset}.");

        return request;
    }

    /// <summary>
    /// Splits a range of strings, each a name and then its value, in two.
    /// </summary>
    static (string[] Names, string[] Values) TakePairs(string[] strings, int start, int end)
    {
        var names = new string[(end - start) / 2];
        var values = new string[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            names[i] = strings[start + i * 2];
            values[i] = strings[start + i * 2 + 1];
        }

        return (names, values);
    }

}
