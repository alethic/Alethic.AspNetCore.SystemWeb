using System;
using System.Collections;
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

#if !NET
    /// <summary>
    /// App_Code whose <c>AppInitialize</c>, which ASP.NET calls as it creates the AppDomain, loads the copy of <c>Shop.dll</c>
    /// in the site's <c>plugins</c>.
    /// </summary>
    const string LoadingAppInitialize = """
        public static class Plugins
        {
            public static void AppInitialize()
            {
                System.Reflection.Assembly.LoadFrom(System.Web.Hosting.HostingEnvironment.MapPath("~/plugins/Shop.dll"));
            }
        }
        """;

    /// <summary>
    /// App_Code whose <c>AppInitialize</c> has the application look for a library that is missing in its <c>App_Data</c>.
    /// </summary>
    const string ResolvingAppInitialize = """
        public static class Libraries
        {
            public static void AppInitialize()
            {
                System.AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
                {
                    string dll = System.Web.Hosting.HostingEnvironment.MapPath("~/App_Data/" + new System.Reflection.AssemblyName(e.Name).Name + ".dll");
                    return System.IO.File.Exists(dll) ? System.Reflection.Assembly.LoadFrom(dll) : null;
                };
            }
        }
        """;

    /// <summary>
    /// Writes how many assemblies called <c>Shop</c> the AppDomain has loaded, and whether the request's <c>order</c> is what
    /// the application's own code calls a <c>Shop.Order</c>.
    /// </summary>
    const string OrderHandler = """
        <%@ WebHandler Language="C#" Class="OrderHandler" %>

        using System.Linq;

        public class OrderHandler : System.Web.IHttpHandler
        {
            public bool IsReusable
            {
                get { return true; }
            }

            public void ProcessRequest(System.Web.HttpContext context)
            {
                bool isOrder = context.Items["order"] is Shop.Order;
                context.Response.Write(System.AppDomain.CurrentDomain.GetAssemblies().Count(a => a.GetName().Name == "Shop") + " " + isOrder);
            }
        }
        """;
#endif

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
            foreach (var (name, value, _) in ValueKinds.Simple)
                options.RequestValues[name] = _ => value;

            options.RequestValues["none"] = _ => null;
            options.RequestValues["fromHost"] = context => context.Request.Headers["X-Test"].ToString();
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, Items(ValueKinds.Simple.Select(kind => kind.Name).Concat(["none", "fromHost"])));
        request.Headers.Add("X-Test", "from the host's request");
        using var response = await host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var (name, _, written) in ValueKinds.Simple)
            Assert.Equal((name, written), (name, Lines.Get(text, name)));

        // which isn't there at all
        Assert.Equal("none", Lines.Get(text, "none"));
        Assert.Equal("System.String: \"from the host's request\"", Lines.Get(text, "fromHost"));
    }

    /// <summary>
    /// A local time in the hour that a fall back repeats arrives on its own pass through it, which its ticks and kind
    /// don't say, and one in the hour that a spring forward skips with its own ticks. Only where the machine's time zone has
    /// daylight saving time: in UTC, as on CI's runners, it skips.
    /// </summary>
    [Fact]
    public async Task LocalTimesAboutDaylightSavingArriveAsThemselves()
    {
        var times = ValueKinds.AroundDaylightSaving();
        Assert.SkipWhen(times == null, $"The machine's time zone, {TimeZoneInfo.Local.Id}, changes its clock for daylight saving time neither this year nor next.");

        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            foreach (var (name, value, _) in times!)
                options.RequestValues[name] = _ => value;
        });

        var text = await host.Client.GetStringAsync(Items(times!.Select(time => time.Name)));

        foreach (var (name, _, written) in times!)
            Assert.Equal((name, written), (name, Lines.Get(text, name)));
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
            foreach (var (name, value, _) in ValueKinds.Other)
                options.RequestValues[name] = _ => value;
        }, log: log);

        using var response = await host.Client.GetAsync(Items(ValueKinds.Other.Select(kind => kind.Name)));
#if NET
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var thrown = Assert.IsType<InvalidOperationException>(Thrown(log));
        Assert.Equal("The request value \"enum\" for the classic ASP.NET application at / is a System.DayOfWeek, which crosses into ASP.NET's AppDomain only through BinaryFormatter. .NET 10 runs BinaryFormatter only in an application that references the System.Runtime.Serialization.Formatters package and sets EnableUnsafeBinaryFormatterSerialization.", thrown.Message);
#else
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var (name, _, written) in ValueKinds.Other)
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
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains("Processing the request to /Values.ashx in ASP.NET AppDomain ") && entry.Contains("The request value \"host\" couldn't be deserialized in ASP.NET's AppDomain: System.IO.FileNotFoundException: Could not load file or assembly 'Alethic.AspNetCore.SystemWeb.Tests, "));
    }

    /// <summary>
    /// The same for a value inside another, of a type that the assembly the application has lacks, as an older build of a library
    /// they share may. In these collections BinaryFormatter by itself puts an object of its own in the value's place, and
    /// throws nothing.
    /// </summary>
    [Theory]
    [InlineData(typeof(Hashtable))]
    [InlineData(typeof(Dictionary<string, object>))]
    public async Task NestedValueOfATypeTheApplicationCantLoadFailsItsRequest(Type collection)
    {
        var log = new LogCapture().Expect("couldn't be deserialized in ASP.NET's AppDomain");
        await using var host = await SiteHost.StartAsync(configure: options => options.RequestValues["settings"] = _ =>
        {
            var settings = (IDictionary)Activator.CreateInstance(collection);
            settings["order"] = new StandIn("Shop.Order", typeof(object).Assembly.FullName);
            return settings;
        }, log: log);

        Assert.Equal(HttpStatusCode.InternalServerError, (await host.Client.GetAsync(Items("settings"))).StatusCode);
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains("Processing the request to /Values.ashx in ASP.NET AppDomain ") && entry.Contains("The request value \"settings\" couldn't be deserialized in ASP.NET's AppDomain: System.TypeLoadException: Could not load type 'Shop.Order' from assembly 'mscorlib, "));
    }

    /// <summary>
    /// The log names what is missing, and not another library that the value's type names, which .NET Framework has in a version
    /// of its own, as it does many of .NET 10's.
    /// </summary>
    [Fact]
    public async Task LogNamesTheLibraryThatTheApplicationLacks()
    {
        var log = new LogCapture().Expect("couldn't be deserialized in ASP.NET's AppDomain");
        await using var host = await SiteHost.StartAsync(configure: options => options.RequestValues["orders"] = _ =>
            new StandIn("System.Collections.Generic.Dictionary`2[[System.Net.HttpStatusCode, System.Net.Primitives, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a],[Shop.Order, Shop]]", typeof(object).Assembly.FullName), log: log);

        Assert.Equal(HttpStatusCode.InternalServerError, (await host.Client.GetAsync(Items("orders"))).StatusCode);
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains("The request value \"orders\" couldn't be deserialized in ASP.NET's AppDomain: System.IO.FileNotFoundException: Could not load file or assembly 'Shop' or one of its dependencies."));
    }

    /// <summary>
    /// An application may have loaded a copy of a library in its <c>bin</c> from another folder, as one with plug-ins does.
    /// .NET Framework tells the two apart, and so do casts: the application's own code goes by the one in <c>bin</c>.
    /// </summary>
    [Fact]
    public async Task ValueIsOfTheTypeThatTheApplicationsOwnCodeKnows()
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            var shop = Compiler.Compile(options.PhysicalPath, "bin", "Shop", "namespace Shop { [System.Serializable] public class Order { } }");
            var plugins = Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "plugins")).FullName;
            File.Copy(shop, Path.Combine(plugins, "Shop.dll"));
            Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "App_Code"));
            File.WriteAllText(Path.Combine(options.PhysicalPath, "App_Code", "Plugins.cs"), LoadingAppInitialize);
            File.WriteAllText(Path.Combine(options.PhysicalPath, "Order.ashx"), OrderHandler);
            options.RequestValues["order"] = _ => new StandIn("Shop.Order", "Shop");
        });

        Assert.Equal("2 True", await host.Client.GetStringAsync("/Order.ashx"));
    }

    /// <summary>
    /// A type loads though another nested in the same class can't, for want of a library that the application doesn't have. The
    /// compiler makes such types too, of async methods and iterators.
    /// </summary>
    [Fact]
    public async Task ValueOfANestedTypeArrivesThoughAnotherInItsClassCantLoad()
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            var parts = Compiler.Compile(options.PhysicalPath, "elsewhere", "Parts", "namespace Parts { public class Part { } }");
            Compiler.Compile(options.PhysicalPath, "bin", "Shop", "namespace Shop { public class Orders { [System.Serializable] public class Query { } class Spare : Parts.Part { } } }", parts);
            options.RequestValues["query"] = _ => new StandIn("Shop.Orders+Query", "Shop");
        });

        Assert.Equal("Shop.Orders+Query: Shop.Orders+Query", Lines.Get(await host.Client.GetStringAsync(Items("query")), "query"));
    }

    /// <summary>
    /// A nested type that can't load itself, for want of such a library, fails the request, by itself or as another's argument.
    /// BinaryFormatter would take the class around it, and the application get an object that it can't tell from a real one.
    /// </summary>
    [Theory]
    [InlineData("Shop.Order+Line", "Shop")]
    [InlineData("Shop.Order+Line[]", "Shop")]
    [InlineData("Shop.Order+Page`1[[System.Int32, mscorlib]]", "Shop")]
    [InlineData("System.Collections.Generic.List`1[[Shop.Order+Line, Shop]]", "mscorlib")]
    public async Task ValueOfANestedTypeThatCantLoadFailsItsRequest(string type, string assembly)
    {
        var log = new LogCapture().Expect("couldn't be deserialized in ASP.NET's AppDomain");
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            var parts = Compiler.Compile(options.PhysicalPath, "elsewhere", "Parts", "namespace Parts { [System.Serializable] public class Part { } }");
            Compiler.Compile(options.PhysicalPath, "bin", "Shop", "namespace Shop { [System.Serializable] public class Order { [System.Serializable] public class Line : Parts.Part { } [System.Serializable] public class Page<T> : Parts.Part { } } }", parts);
            options.RequestValues["lines"] = _ => new Hashtable { ["today"] = new StandIn(type, assembly) };
        }, log: log);

        Assert.Equal(HttpStatusCode.InternalServerError, (await host.Client.GetAsync(Items("lines"))).StatusCode);
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains("The request value \"lines\" couldn't be deserialized in ASP.NET's AppDomain: System.IO.FileNotFoundException: Could not load file or assembly 'Parts, "));
    }

    /// <summary>
    /// A nested type that couldn't load as one request came may do so for the next, once the application can find what it was
    /// missing.
    /// </summary>
    [Fact]
    public async Task ValueOfANestedTypeArrivesOnceItCanLoad()
    {
        string parts = "", found = "";
        var log = new LogCapture().Expect("couldn't be deserialized in ASP.NET's AppDomain");
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            parts = Compiler.Compile(options.PhysicalPath, "elsewhere", "Parts", "namespace Parts { [System.Serializable] public class Part { } }");
            found = Path.Combine(Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "App_Data")).FullName, "Parts.dll");
            Compiler.Compile(options.PhysicalPath, "bin", "Shop", "namespace Shop { [System.Serializable] public class Order { [System.Serializable] public class Line : Parts.Part { } } }", parts);
            Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "App_Code"));
            File.WriteAllText(Path.Combine(options.PhysicalPath, "App_Code", "Libraries.cs"), ResolvingAppInitialize);
            options.RequestValues["line"] = _ => new StandIn("Shop.Order+Line", "Shop");
        }, log: log);

        Assert.Equal(HttpStatusCode.InternalServerError, (await host.Client.GetAsync(Items("line"))).StatusCode);
        File.Copy(parts, found);
        Assert.Equal("Shop.Order+Line: Shop.Order+Line", Lines.Get(await host.Client.GetStringAsync(Items("line")), "line"));
    }

    /// <summary>
    /// An application whose start-up code would find the value's type, but doesn't compile: ASP.NET answers with that error, as it
    /// does without the value.
    /// </summary>
    [Fact]
    public async Task ApplicationThatCannotStartSaysWhy()
    {
        var log = new LogCapture().Expect("ASP.NET could not initialize the application in AppDomain ");
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            options.StartImmediately = false;
            Compiler.Compile(options.PhysicalPath, "App_Data", "Shop", "namespace Shop { [System.Serializable] public class Order { } }");
            Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "App_Code"));
            File.WriteAllText(Path.Combine(options.PhysicalPath, "App_Code", "Libraries.cs"), ResolvingAppInitialize);
            File.WriteAllText(Path.Combine(options.PhysicalPath, "App_Code", "Broken.cs"), "not C#");
            options.RequestValues["order"] = _ => new StandIn("Shop.Order", "Shop");
        }, log: log);

        using var response = await host.Client.GetAsync(Items("order"));
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("Broken.cs", await response.Content.ReadAsStringAsync());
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
            options.RequestValues["guid"] = _ => ValueKinds.Simple.Single(kind => kind.Name == "guid").Value;
        }), httpSys: options => options.EnableResponseCaching = false);

        using var request = new HttpRequestMessage(HttpMethod.Get, Items("fromHost", "guid"));
        request.Headers.Add("X-Test", "through HTTP.sys");
        using var response = await host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal("System.String: \"through HTTP.sys\"", Lines.Get(text, "fromHost"));
        Assert.Equal("System.Guid: 0f8fad5b-d9cb-469f-a165-70867728950e", Lines.Get(text, "guid"));
    }

}
