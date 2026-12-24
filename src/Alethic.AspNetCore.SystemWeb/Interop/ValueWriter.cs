using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Formatters.Binary;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// Writes values as a block in the layout <see cref="NativeValueKind"/> describes, for the .NET Framework side's
/// <c>NativeValueReader</c>: the simple kinds as themselves, anything else as BinaryFormatter serializes it. A value of
/// <c>null</c> is left out, as if it had no name.
/// </summary>
/// <remarks>
/// .NET 9 took BinaryFormatter out: on .NET 10 it runs only in an application that references the
/// System.Runtime.Serialization.Formatters package and sets <c>EnableUnsafeBinaryFormatterSerialization</c>, which turns it
/// on for the whole process. The library does neither, as only the application should; without them, a value that needs
/// BinaryFormatter is refused. Its usual danger, a stream somebody else wrote, doesn't arise here: the host's own objects
/// are serialized here, and the same process deserializes them.
/// </remarks>
static class ValueWriter
{

#if NET
    /// <summary>
    /// Whether BinaryFormatter runs in this process, which on .NET 10 the application decides.
    /// </summary>
    static readonly Lazy<bool> FormatterRuns = new Lazy<bool>(TryFormatter);
#endif

    /// <summary>
    /// Writes <paramref name="values"/> as a block, into an array of its own, those that are <c>null</c> left out. A value
    /// that can't cross fails with what <paramref name="refuse"/> makes of its name, of a sentence that says why and follows
    /// the name, and of BinaryFormatter's exception, if there is one.
    /// </summary>
    public static byte[] Write(IReadOnlyList<KeyValuePair<string, object?>> values, Func<string, string, Exception?, Exception> refuse)
    {
        // what each takes, serializing first what isn't of the simple kinds, as that may fail; then the block
        var kinds = new NativeValueKind[values.Count];
        var serialized = new byte[]?[values.Count];
        var count = 0;
        var length = 4;
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i].Value;
            if (value == null)
                continue;

            var name = values[i].Key;
            kinds[i] = KindOf(value);
            if (kinds[i] == NativeValueKind.Serialized)
                serialized[i] = Serialize(name, value, refuse);

            count++;
            length += 4 + name.Length * 2 + 4 + SizeOf(kinds[i], value, serialized[i]);
        }

        var block = new byte[length];
        var offset = 0;

        void WriteInt(int value)
        {
            BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(offset), value);
            offset += 4;
        }

        void WriteLong(long value)
        {
            BinaryPrimitives.WriteInt64LittleEndian(block.AsSpan(offset), value);
            offset += 8;
        }

        void WriteShort(short value)
        {
            BinaryPrimitives.WriteInt16LittleEndian(block.AsSpan(offset), value);
            offset += 2;
        }

        void WriteBytes(ReadOnlySpan<byte> bytes)
        {
            bytes.CopyTo(block.AsSpan(offset));
            offset += bytes.Length;
        }

        WriteInt(count);
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i].Value;
            if (value == null)
                continue;

            var name = values[i].Key;
            WriteInt(name.Length);
            WriteBytes(MemoryMarshal.AsBytes(name.AsSpan()));
            WriteInt((int)kinds[i]);
            switch (kinds[i])
            {
                case NativeValueKind.Serialized:
                    WriteInt(serialized[i]!.Length);
                    WriteBytes(serialized[i]);
                    break;
                case NativeValueKind.Boolean:
                    block[offset++] = (bool)value ? (byte)1 : (byte)0;
                    break;
                case NativeValueKind.Char:
                    WriteShort(unchecked((short)(char)value));
                    break;
                case NativeValueKind.SByte:
                    block[offset++] = unchecked((byte)(sbyte)value);
                    break;
                case NativeValueKind.Byte:
                    block[offset++] = (byte)value;
                    break;
                case NativeValueKind.Int16:
                    WriteShort((short)value);
                    break;
                case NativeValueKind.UInt16:
                    WriteShort(unchecked((short)(ushort)value));
                    break;
                case NativeValueKind.Int32:
                    WriteInt((int)value);
                    break;
                case NativeValueKind.UInt32:
                    WriteInt(unchecked((int)(uint)value));
                    break;
                case NativeValueKind.Int64:
                    WriteLong((long)value);
                    break;
                case NativeValueKind.UInt64:
                    WriteLong(unchecked((long)(ulong)value));
                    break;
                case NativeValueKind.Single:
                    WriteInt(SingleBits((float)value));
                    break;
                case NativeValueKind.Double:
                    WriteLong(BitConverter.DoubleToInt64Bits((double)value));
                    break;
                case NativeValueKind.Decimal:
                    foreach (var part in decimal.GetBits((decimal)value))
                        WriteInt(part);
                    break;
                case NativeValueKind.DateTime:
                    var time = (DateTime)value;
                    WriteLong(time.Ticks);
                    WriteInt((int)time.Kind);
                    break;
                case NativeValueKind.AmbiguousDaylightTime:
                    WriteLong(((DateTime)value).ToUniversalTime().Ticks);
                    break;
                case NativeValueKind.String:
                    var text = (string)value;
                    WriteInt(text.Length);
                    WriteBytes(MemoryMarshal.AsBytes(text.AsSpan()));
                    break;
                case NativeValueKind.DateTimeOffset:
                    var clock = (DateTimeOffset)value;
                    WriteLong(clock.Ticks);
                    WriteInt((int)(clock.Offset.Ticks / TimeSpan.TicksPerMinute));
                    break;
                case NativeValueKind.TimeSpan:
                    WriteLong(((TimeSpan)value).Ticks);
                    break;
                case NativeValueKind.Guid:
                    WriteBytes(((Guid)value).ToByteArray());
                    break;
                case NativeValueKind.Bytes:
                    var bytes = (byte[])value;
                    WriteInt(bytes.Length);
                    WriteBytes(bytes);
                    break;
            }
        }

        return block;
    }

    /// <summary>
    /// The kind a value goes as. One of the simple kinds by its exact type only: an enum, or an <c>sbyte[]</c>, which the
    /// runtime lets pass for a <c>byte[]</c>, goes through BinaryFormatter, and arrives as itself.
    /// </summary>
    static NativeValueKind KindOf(object value)
    {
        var type = value.GetType();
        if (type.IsEnum)
            return NativeValueKind.Serialized;

        var code = Type.GetTypeCode(type);
        if (code == TypeCode.DateTime && IsAmbiguousDaylightTime((DateTime)value))
            return NativeValueKind.AmbiguousDaylightTime;
        if (code is >= TypeCode.Boolean and <= TypeCode.DateTime or TypeCode.String)
            return (NativeValueKind)code;
        if (type == typeof(DateTimeOffset))
            return NativeValueKind.DateTimeOffset;
        if (type == typeof(TimeSpan))
            return NativeValueKind.TimeSpan;
        if (type == typeof(Guid))
            return NativeValueKind.Guid;
        if (type == typeof(byte[]))
            return NativeValueKind.Bytes;

        return NativeValueKind.Serialized;
    }

    /// <summary>
    /// Whether <paramref name="time"/> is a local time in the hour that a fall back repeats, on its first pass, in daylight
    /// saving time: see <see cref="NativeValueKind.AmbiguousDaylightTime"/>. Only for an ambiguous time does
    /// <c>IsDaylightSavingTime</c> read the bit that tells the passes apart.
    /// </summary>
    static bool IsAmbiguousDaylightTime(DateTime time) => time.Kind == DateTimeKind.Local && TimeZoneInfo.Local.IsAmbiguousTime(time) && time.IsDaylightSavingTime();

    /// <summary>
    /// How many bytes a value of <paramref name="kind"/> takes after its kind.
    /// </summary>
    static int SizeOf(NativeValueKind kind, object value, byte[]? serialized) => kind switch
    {
        NativeValueKind.Serialized => 4 + serialized!.Length,
        NativeValueKind.Boolean or NativeValueKind.SByte or NativeValueKind.Byte => 1,
        NativeValueKind.Char or NativeValueKind.Int16 or NativeValueKind.UInt16 => 2,
        NativeValueKind.Int32 or NativeValueKind.UInt32 or NativeValueKind.Single => 4,
        NativeValueKind.Int64 or NativeValueKind.UInt64 or NativeValueKind.Double or NativeValueKind.TimeSpan or NativeValueKind.AmbiguousDaylightTime => 8,
        NativeValueKind.DateTime or NativeValueKind.DateTimeOffset => 12,
        NativeValueKind.Decimal or NativeValueKind.Guid => 16,
        NativeValueKind.String => 4 + ((string)value).Length * 2,
        NativeValueKind.Bytes => 4 + ((byte[])value).Length,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>
    /// Serializes a value that isn't of the simple kinds with BinaryFormatter, failing it with <paramref name="refuse"/> if
    /// BinaryFormatter can't, or doesn't run here.
    /// </summary>
    static byte[] Serialize(string name, object value, Func<string, string, Exception?, Exception> refuse)
    {
#if NET
        if (!FormatterRuns.Value)
            throw refuse(name, $"is a {value.GetType()}, which crosses into ASP.NET's AppDomain only through BinaryFormatter. .NET 10 runs BinaryFormatter only in an application that references the System.Runtime.Serialization.Formatters package and sets EnableUnsafeBinaryFormatterSerialization.", null);
#endif

        try
        {
            using var stream = new MemoryStream();
#pragma warning disable SYSLIB0011 // which an application turns on itself on .NET 10: see the remarks
            new BinaryFormatter().Serialize(stream, value);
#pragma warning restore SYSLIB0011
            return stream.ToArray();
        }
        catch (Exception e)
        {
            throw refuse(name, $"can't cross into ASP.NET's AppDomain: BinaryFormatter can't serialize its {value.GetType()}.", e);
        }
    }

#if NET
    /// <summary>
    /// Whether BinaryFormatter serializes here: once the application has turned it on, as the in-box one, which .NET 9 took
    /// out, throws <see cref="PlatformNotSupportedException"/>, and the package's throws <see cref="NotSupportedException"/>
    /// while it is off. Not judged from a value's own exception, which its type's <c>GetObjectData</c> may throw for reasons
    /// of its own.
    /// </summary>
    static bool TryFormatter()
    {
        try
        {
#pragma warning disable SYSLIB0011 // as above
            new BinaryFormatter().Serialize(Stream.Null, 0);
#pragma warning restore SYSLIB0011
            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }
#endif

    /// <summary>
    /// The bits of a <c>float</c>, which .NET Framework has no method for.
    /// </summary>
    static unsafe int SingleBits(float value) => *(int*)&value;

}
