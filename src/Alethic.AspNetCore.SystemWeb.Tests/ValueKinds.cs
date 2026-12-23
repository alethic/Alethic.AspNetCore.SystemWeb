using System;
using System.Collections.Generic;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Values of each kind that crosses into ASP.NET's AppDomain, a request's or an application's, with the name each goes
/// under and what <c>Values.ashx</c> writes of it.
/// </summary>
static class ValueKinds
{

    /// <summary>
    /// One of each simple kind, which the library copies itself, at an edge where it has one.
    /// </summary>
    public static readonly (string Name, object Value, string Written)[] Simple =
    [
        ("string", "h\u00E9llo w\u00F6rld \u2713 \U0001F600", "System.String: \"h\u00E9llo w\u00F6rld \u2713 \U0001F600\""),
        ("empty", "", "System.String: \"\""),
        ("bool", true, "System.Boolean: True"),
        ("char", '\u00E9', "System.Char: 233"),
        ("sbyte", sbyte.MinValue, "System.SByte: -128"),
        ("byte", byte.MaxValue, "System.Byte: 255"),
        ("short", short.MinValue, "System.Int16: -32768"),
        ("ushort", ushort.MaxValue, "System.UInt16: 65535"),
        ("int", int.MinValue, "System.Int32: -2147483648"),
        ("uint", uint.MaxValue, "System.UInt32: 4294967295"),
        ("long", long.MinValue, "System.Int64: -9223372036854775808"),
        ("ulong", ulong.MaxValue, "System.UInt64: 18446744073709551615"),

        // a NaN with a payload, and a negative zero
        ("float", BitConverter.ToSingle(BitConverter.GetBytes(0x7FC00001), 0), "System.Single: 7FC00001"),
        ("double", BitConverter.Int64BitsToDouble(unchecked((long)0x8000000000000000)), "System.Double: 8000000000000000"),

        // with its scale
        ("decimal", 1.50m, "System.Decimal: 1.50"),
        ("utc", new DateTime(638_700_000_000_000_001, DateTimeKind.Utc), "System.DateTime: 638700000000000001 Utc"),
        ("local", new DateTime(638_700_000_000_000_002, DateTimeKind.Local), "System.DateTime: 638700000000000002 Local"),
        ("dateTimeOffset", new DateTimeOffset(638_700_000_000_000_003, TimeSpan.FromMinutes(-330)), "System.DateTimeOffset: 638700000000000003 -330"),
        ("timeSpan", TimeSpan.FromTicks(-1), "System.TimeSpan: -1"),
        ("guid", new Guid("0f8fad5b-d9cb-469f-a165-70867728950e"), "System.Guid: 0f8fad5b-d9cb-469f-a165-70867728950e"),
        ("bytes", new byte[] { 0, 1, 255 }, "System.Byte[]: 00-01-FF"),
    ];

    /// <summary>
    /// Values of other kinds, which BinaryFormatter serializes, and the application loads from the .NET Framework.
    /// </summary>
    public static readonly (string Name, object Value, string Written)[] Other =
    [
        ("enum", DayOfWeek.Friday, "System.DayOfWeek: Friday"),
        ("ints", new[] { 1, 2, 3 }, "System.Int32[]: [1,2,3]"),

        // which the runtime lets pass for a byte[], but which arrives as itself
        ("sbytes", new sbyte[] { -1, 2 }, "System.SByte[]: [-1,2]"),
        ("list", new List<string> { "a", "b" }, "System.Collections.Generic.List`1[System.String]: [\"a\",\"b\"]"),
        ("dictionary", new Dictionary<string, int> { ["a"] = 1 }, "System.Collections.Generic.Dictionary`2[System.String,System.Int32]: [[a, 1]]"),
    ];

}
