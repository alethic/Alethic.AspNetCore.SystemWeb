using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.Serialization;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// The values the host gives an application, which it finds in its AppDomain's data, in every AppDomain it has, from
/// <c>Application_Start</c> on: copies of the simple kinds, which the library makes, and of anything else, which
/// BinaryFormatter makes where it runs. That a new AppDomain's warm-ups see them is in <see cref="WarmUpTests"/>.
/// </summary>
public sealed class ApplicationValuesTests
{

    /// <summary>
    /// Has <c>Application_Start</c> keep what the AppDomain's data has under <c>Shop.Name</c>.
    /// </summary>
    const string RememberingGlobalAsax = """
        <%@ Application Language="C#" %>
        <script runat="server">
        void Application_Start(object sender, EventArgs e)
        {
            Application["atStart"] = AppDomain.CurrentDomain.GetData("Shop.Name");
        }
        </script>
        """;

    /// <summary>
    /// App_Code whose <c>AppInitialize</c>, which ASP.NET calls as it creates the AppDomain, keeps as data of its own what
    /// the AppDomain's data has under <c>Shop.Name</c> by then.
    /// </summary>
    const string PeekingAppInitialize = """
        using System;

        public static class PeekAtInitialize
        {
            public static void AppInitialize()
            {
                AppDomain.CurrentDomain.SetData("Test.AtInitialize", AppDomain.CurrentDomain.GetData("Shop.Name") ?? "none");
            }
        }
        """;

    /// <summary>
    /// An assembly for bin whose <c>PreApplicationStartMethod</c>, which ASP.NET calls as it creates the AppDomain, before
    /// <c>AppInitialize</c>, does the same as <see cref="PeekingAppInitialize"/>.
    /// </summary>
    const string PeekingPreApplicationStartMethod = """
        using System;
        using System.Web;

        [assembly: PreApplicationStartMethod(typeof(PeekAtPreStart), "Start")]

        public static class PeekAtPreStart
        {
            public static void Start()
            {
                AppDomain.CurrentDomain.SetData("Test.AtPreStart", AppDomain.CurrentDomain.GetData("Shop.Name") ?? "none");
            }
        }
        """;

    /// <summary>
    /// App_Code whose <c>AppInitialize</c> puts data of its own under <c>Shop.Name</c>.
    /// </summary>
    const string ClaimingAppInitialize = """
        using System;

        public static class Claim
        {
            public static void AppInitialize()
            {
                AppDomain.CurrentDomain.SetData("Shop.Name", "the application's own");
            }
        }
        """;

    /// <summary>
    /// The same, but it then fails.
    /// </summary>
    const string FailingAppInitialize = """
        using System;

        public static class Claim
        {
            public static void AppInitialize()
            {
                AppDomain.CurrentDomain.SetData("Shop.Name", "the application's own");
                throw new InvalidOperationException("It does not start.");
            }
        }
        """;

#if !NET
    /// <summary>
    /// An assembly for bin with a type that throws an exception of the assembly's own as it is deserialized.
    /// </summary>
    const string ClosedShop = """
        using System;
        using System.Runtime.Serialization;

        namespace Shop
        {
            [Serializable]
            public class Order : ISerializable
            {
                protected Order(SerializationInfo info, StreamingContext context)
                {
                    throw new ClosedException();
                }

                public void GetObjectData(SerializationInfo info, StreamingContext context)
                {
                }
            }

            public class ClosedException : Exception
            {
                public ClosedException()
                    : base("The shop is closed.")
                {
                }
            }
        }
        """;
#endif

    /// <summary>
    /// <c>Values.ashx</c>, asked for the AppDomain's data of <paramref name="names"/>.
    /// </summary>
    static string Data(params IEnumerable<string> names) => "/Values.ashx?" + string.Join("&", names.Select(name => "data=" + Uri.EscapeDataString(name)));

    /// <summary>
    /// In each of the ways an application can be hosted, as a step they share publishes them.
    /// </summary>
    [Theory]
    [InlineData(SystemWebRecycling.OnChange)]
    [InlineData(SystemWebRecycling.Overlapped)]
    [InlineData(SystemWebRecycling.Never)]
    public async Task SimpleKindsArriveAsThemselves(SystemWebRecycling recycling)
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            options.Recycling = recycling;
            foreach (var (name, value, _) in ValueKinds.Simple)
                options.ApplicationValues[name] = value;

            options.ApplicationValues["none"] = null;
        });

        var text = await host.Client.GetStringAsync(Data(ValueKinds.Simple.Select(kind => kind.Name).Append("none")));

        foreach (var (name, _, written) in ValueKinds.Simple)
            Assert.Equal((name, written), (name, Lines.Get(text, name)));

        // which isn't there at all
        Assert.Equal("none", Lines.Get(text, "none"));
    }

    /// <summary>
    /// A local time in the hour that a fall back repeats arrives on its own pass through it, as a request value does. Only
    /// where the machine's time zone has daylight saving time: in UTC, as on CI's runners, it skips.
    /// </summary>
    [Fact]
    public async Task LocalTimesAboutDaylightSavingArriveAsThemselves()
    {
        var times = ValueKinds.AroundDaylightSaving();
        Assert.SkipWhen(times == null, $"The machine's time zone, {TimeZoneInfo.Local.Id}, changes its clock for daylight saving time neither this year nor next.");
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            foreach (var (name, value, _) in times!)
                options.ApplicationValues[name] = value;
        });

        var text = await host.Client.GetStringAsync(Data(times!.Select(time => time.Name)));
        foreach (var (name, _, written) in times!)
            Assert.Equal((name, written), (name, Lines.Get(text, name)));
    }

    /// <summary>
    /// Through BinaryFormatter, which a .NET Framework host always has, and a .NET 10 host only if the application has turned
    /// it on, which the tests don't: without it, the mapping fails.
    /// </summary>
    [Fact]
    public async Task OtherKindsCrossThroughBinaryFormatter()
    {
        static void Configure(SystemWebApplicationOptions options)
        {
            foreach (var (name, value, _) in ValueKinds.Other)
                options.ApplicationValues[name] = value;
        }

#if NET
        var thrown = await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await using var host = await SiteHost.StartAsync(configure: Configure);
        });
        Assert.StartsWith("The application value \"enum\" for the classic ASP.NET application at / is a System.DayOfWeek, which crosses into ASP.NET's AppDomain only through BinaryFormatter. .NET 10 runs BinaryFormatter only in an application that references the System.Runtime.Serialization.Formatters package and sets EnableUnsafeBinaryFormatterSerialization.", thrown.Message);
#else
        await using var host = await SiteHost.StartAsync(configure: Configure);
        var text = await host.Client.GetStringAsync(Data(ValueKinds.Other.Select(kind => kind.Name)));

        foreach (var (name, _, written) in ValueKinds.Other)
            Assert.Equal((name, written), (name, Lines.Get(text, name)));
#endif
    }

    [Fact]
    public async Task ApplicationStartSeesThem()
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            File.WriteAllText(Path.Combine(options.PhysicalPath, "Global.asax"), RememberingGlobalAsax);
            options.ApplicationValues["Shop.Name"] = "shop";
        });

        Assert.Equal("System.String: \"shop\"", Lines.Get(await host.Client.GetStringAsync("/Values.ashx?application=atStart"), "atStart"));
    }

    /// <summary>
    /// ASP.NET runs a <c>PreApplicationStartMethod</c> and <c>AppInitialize</c> as it creates the AppDomain, before the
    /// library has anything in it: they see none of the values. A change that has them see the values would be seen here.
    /// </summary>
    [Fact]
    public async Task StartUpCodeBeforeApplicationStartDoesntSeeThem()
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "App_Code"));
            File.WriteAllText(Path.Combine(options.PhysicalPath, "App_Code", "PeekAtInitialize.cs"), PeekingAppInitialize);
            Compiler.Compile(options.PhysicalPath, "bin", "PeekAtPreStart", PeekingPreApplicationStartMethod);
            options.ApplicationValues["Shop.Name"] = "shop";
        });

        var text = await host.Client.GetStringAsync(Data("Test.AtPreStart", "Test.AtInitialize", "Shop.Name"));

        Assert.Equal("System.String: \"none\"", Lines.Get(text, "Test.AtPreStart"));
        Assert.Equal("System.String: \"none\"", Lines.Get(text, "Test.AtInitialize"));
        Assert.Equal("System.String: \"shop\"", Lines.Get(text, "Shop.Name"));
    }

    [Fact]
    public async Task EveryAppDomainHasThem()
    {
        await using var host = await SiteHost.StartAsync(configure: options => options.ApplicationValues["Shop.Name"] = "shop");
        var before = await host.Client.GetStringAsync("/Echo.aspx");

        // a new AppDomain, for a change to web.config
        var file = Path.Combine(host.SitePath, "web.config");
        File.WriteAllText(file, File.ReadAllText(file).Replace("hello from web.config", "edited"));
        var after = await WaitForAsync(host, "/Echo.aspx", text => Lines.Get(text, "greeting") == "edited");
        Assert.NotEqual(Lines.Get(before, "appDomain"), Lines.Get(after, "appDomain"));

        Assert.Equal("System.String: \"shop\"", Lines.Get(await host.Client.GetStringAsync(Data("Shop.Name")), "Shop.Name"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".appVPath")]
    [InlineData("APPBASE")]
    [InlineData("LOADER_OPTIMIZATION")]
    [InlineData("DataDirectory")]
    public async Task MappingRefusesAnEmptyOrReservedName(string name)
    {
        var thrown = await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await using var host = await SiteHost.StartAsync("/legacy", options => options.ApplicationValues[name] = "x");
        });

        var reason = name.StartsWith(".", StringComparison.Ordinal) ? "names that begin with \".\" are kept for ASP.NET's own." : "ASP.NET or the .NET Framework keeps an AppDomain's own data or settings under that name.";
        Assert.StartsWith(name.Length == 0 ? "An application value for the classic ASP.NET application at /legacy has an empty name." : $"The application value \"{name}\" for the classic ASP.NET application at /legacy can't be given: {reason}", thrown.Message);
    }

    [Fact]
    public async Task MappingRefusesAValueBinaryFormatterCantSerialize()
    {
        var thrown = await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await using var host = await SiteHost.StartAsync("/legacy", options => options.ApplicationValues["Shop.Client"] = new NotSerializable());
        });

#if NET
        Assert.StartsWith("The application value \"Shop.Client\" for the classic ASP.NET application at /legacy is a Alethic.AspNetCore.SystemWeb.Tests.ApplicationValuesTests+NotSerializable, which crosses into ASP.NET's AppDomain only through BinaryFormatter.", thrown.Message);
#else
        Assert.StartsWith("The application value \"Shop.Client\" for the classic ASP.NET application at /legacy can't cross into ASP.NET's AppDomain: BinaryFormatter can't serialize its Alethic.AspNetCore.SystemWeb.Tests.ApplicationValuesTests+NotSerializable.", thrown.Message);
        Assert.IsType<SerializationException>(thrown.InnerException);
#endif
    }

#if !NET
    /// <summary>
    /// A type of the host's own, which BinaryFormatter serializes, but which the application's AppDomain can't load, as the
    /// assembly isn't in its <c>bin</c>: the AppDomain isn't created, and the log says why.
    /// </summary>
    [Fact]
    public async Task ValueOfATypeTheApplicationCantLoadFailsTheCreation()
    {
        var log = new LogCapture().Expect("Creating the ASP.NET AppDomain for / at ");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var host = await SiteHost.StartAsync(configure: options => options.ApplicationValues["Shop.Host"] = new HostOnly(), log: log);
        });

        Assert.StartsWith("Creating the ASP.NET AppDomain for / at ", thrown.Message);
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains("Creating the ASP.NET AppDomain for / at ") && entry.Contains("The application value \"Shop.Host\" couldn't be deserialized in ASP.NET's AppDomain: System.IO.FileNotFoundException: Could not load file or assembly 'Alethic.AspNetCore.SystemWeb.Tests, "));
    }

    /// <summary>
    /// The same for a value inside another, of a type that the assembly the application has lacks, as an older build of a library
    /// they share may. In these collections BinaryFormatter by itself puts an object of its own in the value's place, and
    /// throws nothing.
    /// </summary>
    [Theory]
    [InlineData(typeof(Hashtable))]
    [InlineData(typeof(Dictionary<string, object>))]
    public async Task NestedValueOfATypeTheApplicationCantLoadFailsTheCreation(Type collection)
    {
        var settings = (IDictionary)Activator.CreateInstance(collection);
        settings["order"] = new StandIn("Shop.Order", typeof(object).Assembly.FullName);
        var log = new LogCapture().Expect("Creating the ASP.NET AppDomain for / at ");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var host = await SiteHost.StartAsync(configure: options => options.ApplicationValues["Shop.Settings"] = settings, log: log);
        });

        Assert.StartsWith("Creating the ASP.NET AppDomain for / at ", thrown.Message);
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains("Creating the ASP.NET AppDomain for / at ") && entry.Contains("The application value \"Shop.Settings\" couldn't be deserialized in ASP.NET's AppDomain: System.TypeLoadException: Could not load type 'Shop.Order' from assembly 'mscorlib, "));
    }

    /// <summary>
    /// The failure is logged in the default AppDomain, which can't be given an exception of the application's own, as it can't
    /// load its type, and as this one can't be serialized either. The log names the value even so, and has what the exception
    /// says.
    /// </summary>
    [Fact]
    public async Task ValueWhoseTypeThrowsFailsTheCreation()
    {
        var log = new LogCapture().Expect("Creating the ASP.NET AppDomain for / at ");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var host = await SiteHost.StartAsync(configure: options =>
            {
                Compiler.Compile(options.PhysicalPath, "bin", "Shop", ClosedShop);
                options.ApplicationValues["Shop.Order"] = new StandIn("Shop.Order", "Shop");
            }, log: log);
        });

        Assert.StartsWith("Creating the ASP.NET AppDomain for / at ", thrown.Message);
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains("Creating the ASP.NET AppDomain for / at ") && entry.Contains("The application value \"Shop.Order\" couldn't be deserialized in ASP.NET's AppDomain: ") && entry.Contains("Shop.ClosedException: The shop is closed."));
    }

    [Serializable]
    sealed class HostOnly
    {

    }
#endif

    /// <summary>
    /// A name the application's start-up code has given data of its own, which is never overwritten: the AppDomain isn't
    /// created, and the log names the value.
    /// </summary>
    [Fact]
    public async Task NameTheStartUpCodeHasUsedFailsTheCreation()
    {
        var log = new LogCapture().Expect("Creating the ASP.NET AppDomain for / at ");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var host = await SiteHost.StartAsync(configure: options =>
            {
                Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "App_Code"));
                File.WriteAllText(Path.Combine(options.PhysicalPath, "App_Code", "Claim.cs"), ClaimingAppInitialize);
                options.ApplicationValues["Shop.Name"] = "the host's";
            }, log: log);
        });

        Assert.StartsWith("Creating the ASP.NET AppDomain for / at ", thrown.Message);
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains("Creating the ASP.NET AppDomain for / at ") && entry.Contains("The application value \"Shop.Name\" can't be given: the AppDomain has data of that name already, which the application's start-up code may have set."));
    }

    /// <summary>
    /// An application that ASP.NET can't initialize fails with ASP.NET's reason, not with what has become of its values there.
    /// Until ASP.NET has read <c>web.config</c>, no type loads from the application's <c>bin</c>; and start-up code may have
    /// used a value's name before it failed.
    /// </summary>
    [Theory]
    [InlineData("web.config", "<configuration><not closed", "ConfigurationErrorsException")]
    [InlineData("App_Code/Claim.cs", FailingAppInitialize, "It does not start.")]
    public async Task ApplicationThatCannotStartSaysWhy(string file, string content, string error)
    {
        var log = new LogCapture();
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var host = await SiteHost.StartAsync(configure: options =>
            {
                var path = Path.Combine(options.PhysicalPath, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
                options.ApplicationValues["Shop.Name"] = "the host's";
                options.ApplicationValues["Shop.Order"] = ValueKinds.FromBin(options.PhysicalPath).Value;
            }, log: log);
        });

        Assert.StartsWith("ASP.NET could not initialize the application for / at ", thrown.Message);
        Assert.Contains(log.Entries, entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains("ASP.NET could not initialize the application in AppDomain ") && entry.Contains(error));
        Assert.DoesNotContain(log.Entries, entry => entry.Contains("The application value "));
    }

    [Fact]
    public async Task ChangingTheValuesAfterTheMappingDoesNothing()
    {
        SystemWebApplicationOptions? mapped = null;
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            mapped = options;
            options.ApplicationValues["Shop.Kept"] = "as mapped";
            options.StartImmediately = false;
        });

        mapped!.ApplicationValues.Clear();
        mapped.ApplicationValues["Shop.Added"] = "later";
        var text = await host.Client.GetStringAsync(Data("Shop.Kept", "Shop.Added"));

        Assert.Equal("System.String: \"as mapped\"", Lines.Get(text, "Shop.Kept"));
        Assert.Equal("none", Lines.Get(text, "Shop.Added"));
    }

    /// <summary>
    /// Requests a page until <paramref name="done"/> says it changed, failing the test if any request fails.
    /// </summary>
    static async Task<string> WaitForAsync(SiteHost host, string path, Func<string, bool> done)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var response = await host.Client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var text = await response.Content.ReadAsStringAsync();
            if (done(text))
                return text;

            if (stopwatch.Elapsed > TimeSpan.FromSeconds(30))
                Assert.Fail($"{path} did not change within 30 seconds.");

            await Task.Delay(50);
        }
    }

    sealed class NotSerializable
    {

    }

}
