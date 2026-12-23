using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// The values the host gives each request, which the application finds in its <c>HttpContext.Items</c>: copies of the
/// simple kinds, which the library makes, and of anything else, which BinaryFormatter makes where it runs. That a new
/// AppDomain's warm-ups carry none is in <see cref="WarmUpTests"/>.
/// </summary>
public sealed class RequestValuesTests
{

    /// <summary>
    /// One of each simple kind, at an edge where it has one, and what <c>Values.ashx</c> writes of it.
    /// </summary>
    static readonly (string Name, object Value, string Written)[] SimpleKinds =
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
    /// Values of other kinds, which BinaryFormatter serializes, and the application loads from the .NET Framework; and what
    /// <c>Values.ashx</c> writes of each.
    /// </summary>
    static readonly (string Name, object Value, string Written)[] OtherKinds =
    [
        ("enum", DayOfWeek.Friday, "System.DayOfWeek: Friday"),
        ("ints", new[] { 1, 2, 3 }, "System.Int32[]: [1,2,3]"),

        // which the runtime lets pass for a byte[], but which arrives as itself
        ("sbytes", new sbyte[] { -1, 2 }, "System.SByte[]: [-1,2]"),
        ("list", new List<string> { "a", "b" }, "System.Collections.Generic.List`1[System.String]: [\"a\",\"b\"]"),
        ("dictionary", new Dictionary<string, int> { ["a"] = 1 }, "System.Collections.Generic.Dictionary`2[System.String,System.Int32]: [[a, 1]]"),
    ];

    /// <summary>
    /// Has <c>Application_Start</c> keep what its request has under <c>user</c>.
    /// </summary>
    const string RememberingGlobalAsax = """
        <%@ Application Language="C#" %>
        <script runat="server">
        void Application_Start(object sender, EventArgs e)
        {
            Application["atStart"] = HttpContext.Current.Items["user"];
        }
        </script>
        """;

    /// <summary>
    /// <c>Values.ashx</c>, asked for the request's items of <paramref name="names"/>.
    /// </summary>
    static string Items(params IEnumerable<string> names) => "/Values.ashx?" + string.Join("&", names.Select(name => "item=" + Uri.EscapeDataString(name)));

    /// <summary>
    /// What the host logged as the exception that ended a request in its middleware.
    /// </summary>
    static Exception Thrown(LogCapture log) => Assert.Single(log.Records, record => record.Exception != null).Exception!;

    [Fact]
    public async Task SimpleKindsArriveAsThemselves()
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            foreach (var (name, value, _) in SimpleKinds)
                options.RequestValues[name] = _ => value;

            options.RequestValues["none"] = _ => null;
            options.RequestValues["fromHost"] = context => context.Request.Headers["X-Test"].ToString();
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, Items(SimpleKinds.Select(kind => kind.Name).Concat(["none", "fromHost"])));
        request.Headers.Add("X-Test", "from the host's request");
        using var response = await host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var (name, _, written) in SimpleKinds)
            Assert.Equal((name, written), (name, Lines.Get(text, name)));

        // which isn't there at all
        Assert.Equal("none", Lines.Get(text, "none"));
        Assert.Equal("System.String: \"from the host's request\"", Lines.Get(text, "fromHost"));
    }

    /// <summary>
    /// Through BinaryFormatter, which a .NET Framework host always has, and a .NET 10 host only if the application has turned
    /// it on, which the tests don't: without it, the request fails in the middleware, before anything of it crosses.
    /// </summary>
    [Fact]
    public async Task OtherKindsCrossThroughBinaryFormatter()
    {
        var log = new LogCapture().Expect("for the classic ASP.NET application at / is a ");
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            foreach (var (name, value, _) in OtherKinds)
                options.RequestValues[name] = _ => value;
        }, log: log);

        using var response = await host.Client.GetAsync(Items(OtherKinds.Select(kind => kind.Name)));
#if NET
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var thrown = Assert.IsType<InvalidOperationException>(Thrown(log));
        Assert.Equal("The request value \"enum\" for the classic ASP.NET application at / is a System.DayOfWeek, which crosses into ASP.NET's AppDomain only through BinaryFormatter. .NET 10 runs BinaryFormatter only in an application that references the System.Runtime.Serialization.Formatters package and sets EnableUnsafeBinaryFormatterSerialization.", thrown.Message);
#else
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var (name, _, written) in OtherKinds)
            Assert.Equal((name, written), (name, Lines.Get(text, name)));
#endif
    }

    /// <summary>
    /// The host's <c>HttpContext</c>, which no serializer copies.
    /// </summary>
    [Fact]
    public async Task ValueBinaryFormatterCantSerializeFailsItsRequest()
    {
        var log = new LogCapture().Expect("The request value \"context\"");
        await using var host = await SiteHost.StartAsync(configure: options => options.RequestValues["context"] = context => context, log: log);

        Assert.Equal(HttpStatusCode.InternalServerError, (await host.Client.GetAsync(Items("context"))).StatusCode);
        var thrown = Assert.IsType<InvalidOperationException>(Thrown(log));
#if NET
        Assert.Equal("The request value \"context\" for the classic ASP.NET application at / is a Microsoft.AspNetCore.Http.DefaultHttpContext, which crosses into ASP.NET's AppDomain only through BinaryFormatter. .NET 10 runs BinaryFormatter only in an application that references the System.Runtime.Serialization.Formatters package and sets EnableUnsafeBinaryFormatterSerialization.", thrown.Message);
#else
        Assert.Equal("The request value \"context\" for the classic ASP.NET application at / can't cross into ASP.NET's AppDomain: BinaryFormatter can't serialize its Microsoft.AspNetCore.Http.DefaultHttpContext.", thrown.Message);
        Assert.IsType<SerializationException>(thrown.InnerException);
#endif
    }

    /// <summary>
    /// The function's own exception, as it threw it, before the library holds anything of the request: not even the
    /// AppDomain it would have gone to, which only a request creates here.
    /// </summary>
    [Fact]
    public async Task WhatAFunctionThrowsComesOutOfTheMiddleware()
    {
        var log = new LogCapture().Expect("Thrown by the test.");
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            options.StartImmediately = false;
            options.RequestValues["throws"] = _ => throw new InvalidOperationException("Thrown by the test.");
        }, log: log);

        Assert.Equal(HttpStatusCode.InternalServerError, (await host.Client.GetAsync(Items("throws"))).StatusCode);
        var thrown = Assert.IsType<InvalidOperationException>(Thrown(log));
        Assert.Equal("Thrown by the test.", thrown.Message);
        Assert.Empty(LogCapture.EntriesFor(log.AppId));
    }

#if !NET
    /// <summary>
    /// A type of the host's own, which BinaryFormatter serializes, but which the application's AppDomain can't load, as the
    /// assembly isn't in its <c>bin</c>: the request fails there, before any of its code runs, and the log says why.
    /// </summary>
    [Fact]
    public async Task ValueOfATypeTheApplicationCantLoadFailsItsRequest()
    {
        var log = new LogCapture().Expect("couldn't be deserialized in ASP.NET's AppDomain");
        await using var host = await SiteHost.StartAsync(configure: options => options.RequestValues["host"] = _ => new HostOnly(), log: log);

        Assert.Equal(HttpStatusCode.InternalServerError, (await host.Client.GetAsync(Items("host"))).StatusCode);
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains("Processing the request to /Values.ashx in ASP.NET AppDomain ") && entry.Contains("The request value \"host\" couldn't be deserialized in ASP.NET's AppDomain: Unable to find assembly 'Alethic.AspNetCore.SystemWeb.Tests, "));
    }

    [Serializable]
    sealed class HostOnly
    {

    }
#endif

    [Fact]
    public async Task NoFunctionRunsForAnAnswerOfTheMiddlewaresOwn()
    {
        var runs = 0;
        await using var host = await SiteHost.StartAsync(configure: options => options.RequestValues["runs"] = _ => Interlocked.Increment(ref runs));

        // a hidden segment, and a folder without its slash
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/bin/Hidden.dll")).StatusCode);
        Assert.Equal(HttpStatusCode.MovedPermanently, (await host.Client.GetAsync("/folder")).StatusCode);
        Assert.Equal(0, Volatile.Read(ref runs));

        Assert.Equal("System.Int32: 1", Lines.Get(await host.Client.GetStringAsync(Items("runs")), "runs"));
    }

    /// <summary>
    /// As ASP.NET has put them in the request's context before it runs any of the application's code, the first
    /// <c>Application_Start</c> included.
    /// </summary>
    [Fact]
    public async Task ApplicationStartSeesItsRequestsValues()
    {
        var users = new[] { "first", "second" };
        var next = 0;
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            File.WriteAllText(Path.Combine(options.PhysicalPath, "Global.asax"), RememberingGlobalAsax);
            options.RequestValues["user"] = _ => users[Interlocked.Increment(ref next) - 1];
        });

        var first = await host.Client.GetStringAsync("/Values.ashx?item=user&application=atStart");
        Assert.Equal("System.String: \"first\"", Lines.Get(first, "user"));
        Assert.Equal("System.String: \"first\"", Lines.Get(first, "atStart"));

        var second = await host.Client.GetStringAsync("/Values.ashx?item=user&application=atStart");
        Assert.Equal("System.String: \"second\"", Lines.Get(second, "user"));
        Assert.Equal("System.String: \"first\"", Lines.Get(second, "atStart"));
    }

    [Fact]
    public async Task MappingRefusesAnEmptyNameOrNoFunction()
    {
        var empty = await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await using var host = await SiteHost.StartAsync("/legacy", options => options.RequestValues[""] = _ => 1);
        });
        Assert.StartsWith("A request value for the classic ASP.NET application at /legacy has an empty name.", empty.Message);

        var none = await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await using var host = await SiteHost.StartAsync("/legacy", options => options.RequestValues["user"] = null!);
        });
        Assert.StartsWith("The request value \"user\" for the classic ASP.NET application at /legacy is null: give it a function, which may return null for a request without the value.", none.Message);
    }

    [Fact]
    public async Task ChangingTheValuesAfterTheMappingDoesNothing()
    {
        SystemWebApplicationOptions? mapped = null;
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            mapped = options;
            options.RequestValues["kept"] = _ => "as mapped";
        });

        mapped!.RequestValues.Clear();
        mapped.RequestValues["added"] = _ => "later";
        var text = await host.Client.GetStringAsync(Items("kept", "added"));

        Assert.Equal("System.String: \"as mapped\"", Lines.Get(text, "kept"));
        Assert.Equal("none", Lines.Get(text, "added"));
    }

    [Fact]
    public async Task ValuesCrossUnderHttpSysToo()
    {
        await using var host = await SiteHost.StartAsync((app, site) => app.MapSystemWeb("/", site, options =>
        {
            options.RequestValues["fromHost"] = context => context.Request.Headers["X-Test"].ToString();
            options.RequestValues["guid"] = _ => SimpleKinds.Single(kind => kind.Name == "guid").Value;
        }), httpSys: options => options.EnableResponseCaching = false);

        using var request = new HttpRequestMessage(HttpMethod.Get, Items("fromHost", "guid"));
        request.Headers.Add("X-Test", "through HTTP.sys");
        using var response = await host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal("System.String: \"through HTTP.sys\"", Lines.Get(text, "fromHost"));
        Assert.Equal("System.Guid: 0f8fad5b-d9cb-469f-a165-70867728950e", Lines.Get(text, "guid"));
    }

}
