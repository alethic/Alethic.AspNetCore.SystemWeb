namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// What a value in a block of values is, and so what follows it there. A block is an <c>int</c> count, then for each value
/// an <c>int</c> length in chars and the UTF-16 name, an <c>int</c> kind, and the value as its kind says; little-endian, as
/// the request block is. A kind's number is <see cref="System.TypeCode"/>'s, where that has one.
/// </summary>
/// <remarks>
/// Compiled into both Alethic.AspNetCore.SystemWeb and Alethic.AspNetCore.SystemWeb.Shim, so the two sides read one layout:
/// the host's <c>ValueWriter</c> writes a block, the .NET Framework side's <c>NativeValueReader</c> reads it.
/// </remarks>
enum NativeValueKind
{

    /// <summary>
    /// Anything that isn't one of the kinds below: an <c>int</c> length, then the value as BinaryFormatter serializes it.
    /// </summary>
    Serialized = 1,

    /// <summary>
    /// A byte, 0 or 1.
    /// </summary>
    Boolean = 3,

    /// <summary>
    /// Two bytes.
    /// </summary>
    Char = 4,

    /// <summary>
    /// A byte.
    /// </summary>
    SByte = 5,

    /// <summary>
    /// A byte.
    /// </summary>
    Byte = 6,

    /// <summary>
    /// Two bytes.
    /// </summary>
    Int16 = 7,

    /// <summary>
    /// Two bytes.
    /// </summary>
    UInt16 = 8,

    /// <summary>
    /// Four bytes.
    /// </summary>
    Int32 = 9,

    /// <summary>
    /// Four bytes.
    /// </summary>
    UInt32 = 10,

    /// <summary>
    /// Eight bytes.
    /// </summary>
    Int64 = 11,

    /// <summary>
    /// Eight bytes.
    /// </summary>
    UInt64 = 12,

    /// <summary>
    /// Its four bytes, NaN payloads and all.
    /// </summary>
    Single = 13,

    /// <summary>
    /// Its eight bytes, NaN payloads and all.
    /// </summary>
    Double = 14,

    /// <summary>
    /// Four <c>int</c>s, as <c>decimal.GetBits</c> gives them: not its bytes in memory, which the two runtimes lay out
    /// differently.
    /// </summary>
    Decimal = 15,

    /// <summary>
    /// A <c>long</c> of ticks, then an <c>int</c>, its <c>DateTimeKind</c>.
    /// </summary>
    DateTime = 16,

    /// <summary>
    /// An <c>int</c> length in chars, then UTF-16 chars.
    /// </summary>
    String = 18,

    /// <summary>
    /// A <c>long</c> of ticks of its clock time, then an <c>int</c>, its offset in minutes.
    /// </summary>
    DateTimeOffset = 32,

    /// <summary>
    /// A <c>long</c> of ticks.
    /// </summary>
    TimeSpan = 33,

    /// <summary>
    /// Its 16 bytes, as <c>Guid.ToByteArray</c> gives them.
    /// </summary>
    Guid = 34,

    /// <summary>
    /// A <c>byte[]</c>: an <c>int</c> length, then the bytes.
    /// </summary>
    Bytes = 35,

}
