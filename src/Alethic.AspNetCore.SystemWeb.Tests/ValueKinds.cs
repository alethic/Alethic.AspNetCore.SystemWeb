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
        ("unspecified", new DateTime(638_700_000_000_000_004, DateTimeKind.Unspecified), "System.DateTime: 638700000000000004 Unspecified"),
        ("dateTimeOffset", new DateTimeOffset(638_700_000_000_000_003, TimeSpan.FromMinutes(-330)), "System.DateTimeOffset: 638700000000000003 -330"),
        ("timeSpan", TimeSpan.FromTicks(-1), "System.TimeSpan: -1"),
        ("guid", new Guid("0f8fad5b-d9cb-469f-a165-70867728950e"), "System.Guid: 0f8fad5b-d9cb-469f-a165-70867728950e"),
        ("bytes", new byte[] { 0, 1, 255 }, "System.Byte[]: 00-01-FF"),
    ];

    /// <summary>
    /// A value of a type from the <c>bin</c> of the site at <paramref name="site"/>, where this puts its library. On .NET 10,
    /// where it takes BinaryFormatter, which the tests don't turn on, a string.
    /// </summary>
    public static (object Value, string Written) FromBin(string site)
    {
#if NET
        return ("order", "System.String: \"order\"");
#else
        Compiler.Compile(site, "bin", "Shop", "namespace Shop { [System.Serializable] public class Order { } }");
        return (new StandIn("Shop.Order", "Shop"), "Shop.Order: Shop.Order");
#endif
    }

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
#if !NET

        // from a .NET 10 host: generic types over what .NET 10 has in System.Private.CoreLib, and an enum that it has in an
        // assembly of which .NET Framework has another version
        ("timeSpans", StandIn.ListFromNet10(TimeSpan.FromTicks(1), TimeSpan.FromTicks(-1)), "System.Collections.Generic.List`1[System.TimeSpan]: [1,-1]"),
        ("days", StandIn.ListFromNet10(DayOfWeek.Monday, DayOfWeek.Friday), "System.Collections.Generic.List`1[System.DayOfWeek]: [Monday,Friday]"),
        ("status", new StandIn("System.Net.HttpStatusCode", "System.Net.Primitives, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a", ("value__", 404)), "System.Net.HttpStatusCode: NotFound"),
#endif
    ];

    /// <summary>
    /// Local times about the machine's changes of clock for daylight saving time, and what <c>Values.ashx</c> writes of each;
    /// <c>null</c> if its time zone has none this year or next. A time in the hour that a fall back repeats, on its first
    /// pass, in daylight saving time, as <c>ToLocalTime</c> gives it; the same clock time on the second pass, in standard
    /// time, with the same ticks and kind, which <c>DateTime</c> tells apart by a bit that neither shows; and a time in the
    /// hour that a spring forward skips, which no clock shows, but a <c>DateTime</c> can hold.
    /// </summary>
    public static (string Name, object Value, string Written)[]? AroundDaylightSaving()
    {
        var zone = TimeZoneInfo.Local;
        var start = new DateTime(DateTime.UtcNow.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime? daylight = null;
        for (var utc = start; daylight == null && utc < start.AddYears(2); utc = utc.AddMinutes(15))
        {
            var local = utc.ToLocalTime();
            if (zone.IsAmbiguousTime(local) && local.IsDaylightSavingTime())
                daylight = local;
        }

        DateTime? skipped = null;
        for (var clock = new DateTime(start.Ticks, DateTimeKind.Local); skipped == null && clock < start.AddYears(2); clock = clock.AddMinutes(15))
            if (zone.IsInvalidTime(clock))
                skipped = clock;

        if (daylight is not { } first || skipped is not { } gap)
            return null;

        var second = new DateTime(first.Ticks, DateTimeKind.Local);
        return
        [
            ("daylight", first, $"System.DateTime: {first.Ticks} Local, daylight saving time"),
            ("standard", second, $"System.DateTime: {second.Ticks} Local, standard time"),
            ("skipped", gap, $"System.DateTime: {gap.Ticks} Local"),
        ];
    }

}
