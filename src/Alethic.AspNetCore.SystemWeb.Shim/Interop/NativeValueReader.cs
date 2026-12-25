using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Formatters.Binary;
using System.Web.Hosting;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Shim.Hosting;

namespace Alethic.AspNetCore.SystemWeb.Shim.Interop;

/// <summary>
/// Reads a block of values the host wrote into native memory, in the layout <see cref="NativeValueKind"/> describes: the
/// simple kinds as themselves, and what came through BinaryFormatter as a <see cref="Serialized"/>, for
/// <see cref="Deserialize"/> to make the value of where a failure can be told. The host's <c>ValueWriter</c> writes it.
/// </summary>
static unsafe class NativeValueReader
{

    /// <summary>
    /// Reads the block at <paramref name="offset"/> within the <paramref name="length"/> bytes at <paramref name="p"/>, and
    /// moves the offset past it.
    /// </summary>
    public static void Read(byte* p, ref int offset, int length, out string[] names, out object[] values)
    {
        var count = ReadInt(p, ref offset, length);
        if (count < 0)
            throw new InvalidOperationException($"A block of values says it has {count}.");

        names = new string[count];
        values = new object[count];
        for (var i = 0; i < count; i++)
        {
            names[i] = ReadString(p, ref offset, length);
            var kind = (NativeValueKind)ReadInt(p, ref offset, length);
            values[i] = kind switch
            {
                NativeValueKind.Serialized => new Serialized(ReadBytes(p, ref offset, length, ReadInt(p, ref offset, length))),
                NativeValueKind.Boolean => *Take(p, ref offset, length, 1) != 0,
                NativeValueKind.Char => (char)*(ushort*)Take(p, ref offset, length, 2),
                NativeValueKind.SByte => (sbyte)*Take(p, ref offset, length, 1),
                NativeValueKind.Byte => *Take(p, ref offset, length, 1),
                NativeValueKind.Int16 => *(short*)Take(p, ref offset, length, 2),
                NativeValueKind.UInt16 => *(ushort*)Take(p, ref offset, length, 2),
                NativeValueKind.Int32 => ReadInt(p, ref offset, length),
                NativeValueKind.UInt32 => (uint)ReadInt(p, ref offset, length),
                NativeValueKind.Int64 => ReadLong(p, ref offset, length),
                NativeValueKind.UInt64 => (ulong)ReadLong(p, ref offset, length),
                NativeValueKind.Single => *(float*)Take(p, ref offset, length, 4),
                NativeValueKind.Double => BitConverter.Int64BitsToDouble(ReadLong(p, ref offset, length)),
                NativeValueKind.Decimal => new decimal(new[] { ReadInt(p, ref offset, length), ReadInt(p, ref offset, length), ReadInt(p, ref offset, length), ReadInt(p, ref offset, length) }),
                NativeValueKind.DateTime => new DateTime(ReadLong(p, ref offset, length), (DateTimeKind)ReadInt(p, ref offset, length)),
                NativeValueKind.String => ReadString(p, ref offset, length),
                NativeValueKind.DateTimeOffset => new DateTimeOffset(ReadLong(p, ref offset, length), TimeSpan.FromTicks(ReadInt(p, ref offset, length) * TimeSpan.TicksPerMinute)),
                NativeValueKind.TimeSpan => new TimeSpan(ReadLong(p, ref offset, length)),
                NativeValueKind.Guid => new Guid(ReadBytes(p, ref offset, length, 16)),
                NativeValueKind.Bytes => ReadBytes(p, ref offset, length, ReadInt(p, ref offset, length)),
                NativeValueKind.AmbiguousDaylightTime => new DateTime(ReadLong(p, ref offset, length), DateTimeKind.Utc).ToLocalTime(),
                _ => throw new InvalidOperationException($"The value \"{names[i]}\" is of kind {(int)kind}, which there isn't."),
            };
        }
    }

    /// <summary>
    /// Deserializes what <see cref="Read"/> left as a <see cref="Serialized"/>, in the AppDomain that calls, where its type,
    /// and that of everything in it, must load: see <see cref="ValueBinder"/>. One that fails throws an exception that names
    /// it, as the <paramref name="what"/> it is, and has the text of the exception it failed with. Returns <c>false</c> if the
    /// application is to go without the values, as ASP.NET answers this AppDomain's requests in its place: with why it could not
    /// initialize the application, or with <c>App_Offline.htm</c>.
    /// </summary>
    public static bool Deserialize(string what, string[] names, object[] values)
    {
        // what is wrong with the application may keep the types from loading too, as a web.config that doesn't parse does
        if (HostingEnvironment.InitializationException != null)
            return false;

        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] is not Serialized serialized)
                continue;

            try
            {
                using var stream = new MemoryStream(serialized.Bytes, false);
                values[i] = new BinaryFormatter { Binder = new ValueBinder() }.Deserialize(stream);
            }
            catch (Exception e)
            {
                // partway through a deployment, say, which has taken the library of the type out of bin, and has the file there
                // meanwhile
                if (HostingInternals.IsOffline() == true)
                    return false;

                // the text alone: an application value's failure goes to the default AppDomain, and if that can't be given the
                // exception inside, one of the application's own types say, remoting throws one there that names no value
                throw new InvalidOperationException($"The {what} \"{names[i]}\" couldn't be deserialized in ASP.NET's AppDomain: {e}");
            }
        }

        return true;
    }

    /// <summary>
    /// Moves past the next <paramref name="count"/> bytes, which must all be within the block, and returns where they start.
    /// </summary>
    static byte* Take(byte* p, ref int offset, int length, long count)
    {
        if (count < 0 || offset + count > length)
            throw new InvalidOperationException("A block of values ended early.");

        var start = p + offset;
        offset += (int)count;
        return start;
    }

    static int ReadInt(byte* p, ref int offset, int length) => *(int*)Take(p, ref offset, length, 4);

    static long ReadLong(byte* p, ref int offset, int length)
    {
        var low = (uint)ReadInt(p, ref offset, length);
        return ((long)ReadInt(p, ref offset, length) << 32) | low;
    }

    static string ReadString(byte* p, ref int offset, int length)
    {
        var chars = ReadInt(p, ref offset, length);
        return new string((char*)Take(p, ref offset, length, (long)chars * 2), 0, chars);
    }

    static byte[] ReadBytes(byte* p, ref int offset, int length, int count)
    {
        var bytes = new byte[Math.Max(count, 0)];
        Marshal.Copy((IntPtr)Take(p, ref offset, length, count), bytes, 0, bytes.Length);
        return bytes;
    }

    /// <summary>
    /// A value that came through BinaryFormatter, still serialized: copied out of the host's memory, which is the host's
    /// for the length of the call only.
    /// </summary>
    public sealed class Serialized
    {

        public Serialized(byte[] bytes)
        {
            Bytes = bytes;
        }

        public byte[] Bytes { get; }

    }

}
