using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Logging;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// An AppDomain that ASP.NET could stop, or begins to, while it is being created. Each test has its own copy, with
/// App_Code that ASP.NET runs while it creates the AppDomain. Not beside other tests: AppDomains are created one at a
/// time, and most of these wait for two or more in a row within the library's deadlines, while some hold a creation open.
/// </summary>
[Collection(typeof(SerialCollection))]
public sealed class CreationTests
{

    /// <summary>
    /// App_Code whose <c>AppInitialize</c>, which ASP.NET calls while it creates the AppDomain and before the library's
    /// <c>NativeHost</c> is created there, puts a table of its own in place of ASP.NET's table of registered objects. It
    /// sees the <c>NativeHost</c> as ASP.NET registers it, and writes to <c>App_Data\watched</c> whether the callback its
    /// <c>Stop</c> calls into the host is wired by then: <c>wired</c>, <c>not wired</c>, or what went wrong.
    /// </summary>
    const string WatchingAppInitialize = @"
using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Web;
using System.Web.Hosting;

public static class Watch
{
    const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    public static void AppInitialize()
    {
        object environment = typeof(HostingEnvironment).GetField(""_theHostingEnvironment"", Flags).GetValue(null);
        FieldInfo registered = typeof(HostingEnvironment).GetField(""_registeredObjects"", Flags);
        lock (environment)
            registered.SetValue(environment, new Registered((Hashtable)registered.GetValue(environment)));
    }

    sealed class Registered : Hashtable
    {
        public Registered(Hashtable objects) : base(objects)
        {
        }

        public override object this[object key]
        {
            get { return base[key]; }
            set
            {
                if (!ContainsKey(key) && key.GetType().FullName == ""Alethic.AspNetCore.SystemWeb.Shim.NativeHost"")
                    Write(key.GetType().Assembly);

                base[key] = value;
            }
        }
    }

    static void Write(Assembly library)
    {
        string outcome;
        try
        {
            FieldInfo hostStopping = library.GetType(""Alethic.AspNetCore.SystemWeb.Shim.Interop.HostCallbacks"", true).GetField(""hostStopping"", Flags);
            outcome = (IntPtr)hostStopping.GetValue(null) != IntPtr.Zero ? ""wired"" : ""not wired"";
        }
        catch (Exception e)
        {
            outcome = e.ToString();
        }

        File.WriteAllText(Path.Combine(HttpRuntime.AppDomainAppPath, ""App_Data"", ""watched""), outcome);
    }
}
";

    /// <summary>
    /// App_Code whose <c>AppInitialize</c>, in the site's first AppDomain only, starts a shutdown while ASP.NET creates
    /// the AppDomain, as a deployment's change to <c>bin</c> would; ASP.NET goes ahead with it once the AppDomain is
    /// created, after waiting out file changes if web.config has it wait. It also registers an object that holds up
    /// ASP.NET's pass over the registered objects by a second, so that the pass has ended only after the library's
    /// <c>NativeHost</c> could have registered. <c>App_Data\unloaded</c> follows when that AppDomain unloads.
    /// </summary>
    const string UnloadingAppInitialize = @"
using System;
using System.IO;
using System.Threading;
using System.Web;
using System.Web.Hosting;

public static class Unload
{
    public static void AppInitialize()
    {
        string data = Path.Combine(HttpRuntime.AppDomainAppPath, ""App_Data"");
        if (File.Exists(Path.Combine(data, ""created"")))
            return;

        File.WriteAllText(Path.Combine(data, ""created""), """");
        AppDomain.CurrentDomain.DomainUnload += delegate
        {
            try
            {
                File.WriteAllText(Path.Combine(data, ""unloaded""), """");
            }
            catch
            {
            }
        };

        HostingEnvironment.RegisterObject(new Slow());

        // on another thread, which waits for the AppDomain to be created; this one waits for it to have begun
        new Thread(HttpRuntime.UnloadAppDomain).Start();
        while (HostingEnvironment.ShutdownReason == ApplicationShutdownReason.None)
            Thread.Sleep(10);
    }

    sealed class Slow : IRegisteredObject
    {
        public void Stop(bool immediate)
        {
            if (!immediate)
                Thread.Sleep(1000);

            HostingEnvironment.UnregisterObject(this);
        }
    }
}
";

    /// <summary>
    /// App_Code whose <c>AppInitialize</c>, in the site's first AppDomain only, starts a shutdown on a thread that holds
    /// HostingEnvironment's lock throughout. The shutdown takes the AppDomain out of ApplicationManager's table as soon
    /// as <c>CreateObject</c> has put it there, and only then, the lock free again, can <c>CreateObject</c> create the
    /// object it creates the AppDomain around: so the AppDomain has left the table by the time <c>CreateObject</c>
    /// returns. <c>App_Data\unloaded</c> follows when that AppDomain unloads, saying whether the library's assembly was
    /// ever loaded into it.
    /// </summary>
    const string LeavingAppInitialize = @"
using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Web;
using System.Web.Hosting;

public static class Leave
{
    public static void AppInitialize()
    {
        string data = Path.Combine(HttpRuntime.AppDomainAppPath, ""App_Data"");
        if (File.Exists(Path.Combine(data, ""created"")))
            return;

        File.WriteAllText(Path.Combine(data, ""created""), """");
        AppDomain.CurrentDomain.DomainUnload += delegate
        {
            try
            {
                bool loaded = false;
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    loaded |= assembly.GetName().Name == ""Alethic.AspNetCore.SystemWeb.Shim"";

                File.WriteAllText(Path.Combine(data, ""unloaded""), loaded ? ""library loaded"" : ""library not loaded"");
            }
            catch
            {
            }
        };

        object environment = typeof(HostingEnvironment).GetField(""_theHostingEnvironment"", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        ManualResetEvent locked = new ManualResetEvent(false);
        new Thread(delegate ()
        {
            lock (environment)
            {
                locked.Set();
                HttpRuntime.UnloadAppDomain();
            }
        }).Start();
        locked.WaitOne();
    }
}
";

    /// <summary>
    /// Start-up code that, in the site's first AppDomain only, calls <c>HttpRuntime.UnloadAppDomain()</c> itself, on the
    /// thread creating the AppDomain, as start-up code that restarts the application once it has written its first-run
    /// settings might: in App_Code, as its <c>AppInitialize</c>, or in bin, named by a <c>PreApplicationStartMethod</c>.
    /// ASP.NET then takes the AppDomain out of ApplicationManager's table before it has put it there, and puts it there
    /// once it is created, where it stays until it unloads: unless it has unloaded by then, as on a busy machine it may,
    /// when <c>CreateObject</c> throws instead, as <see cref="LingeringSelfUnloadingStartUp"/> has it do every time.
    /// <c>App_Data\created</c> says which AppDomain that is, and under which app ID; <c>App_Data\unloaded</c> follows when
    /// it unloads.
    /// </summary>
    const string SelfUnloadingStartUp = @"
using System;
using System.IO;
using System.Web;

public static class Restart
{
    public static void AppInitialize()
    {
        string data = Path.Combine(HttpRuntime.AppDomainAppPath, ""App_Data"");
        if (File.Exists(Path.Combine(data, ""created"")))
            return;

        File.WriteAllText(Path.Combine(data, ""created""), ""appDomain: "" + AppDomain.CurrentDomain.Id + "" "" + HttpRuntime.AppDomainId + ""\nappId: "" + HttpRuntime.AppDomainAppId + ""\n"");
        AppDomain.CurrentDomain.DomainUnload += delegate
        {
            try
            {
                File.WriteAllText(Path.Combine(data, ""unloaded""), """");
            }
            catch
            {
            }
        };

        HttpRuntime.UnloadAppDomain();
    }
}
";

    /// <summary>
    /// Start-up code that does what <see cref="SelfUnloadingStartUp"/> does and then goes on, as start-up code with more to
    /// do after asking for the restart might: here until the unload aborts it, for 20 seconds at most. ASP.NET unloads the
    /// AppDomain a third of a second or so after it was asked, while <c>CreateObject</c> is still creating it and before
    /// it has put it in ApplicationManager's table, and <c>CreateObject</c> throws, which ASP.NET also reports in the
    /// Windows Application event log. On the thread creating the AppDomain, as only from there can the unload come while
    /// start-up code runs: from any other, ASP.NET's shutdown waits for ApplicationManager's lock for the app ID, which
    /// <c>CreateObject</c> holds until the start-up code has returned and it has put the AppDomain in its table. As the
    /// AppDomain begins to unload, <c>App_Data\unloaded</c> says whether the start-up code had returned, and whether the
    /// library's assembly was ever loaded into it.
    /// </summary>
    const string LingeringSelfUnloadingStartUp = @"
using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Web;

public static class Restart
{
    static volatile bool returned;

    public static void AppInitialize()
    {
        string data = Path.Combine(HttpRuntime.AppDomainAppPath, ""App_Data"");
        if (File.Exists(Path.Combine(data, ""created"")))
            return;

        File.WriteAllText(Path.Combine(data, ""created""), ""appDomain: "" + AppDomain.CurrentDomain.Id + "" "" + HttpRuntime.AppDomainId + ""\nappId: "" + HttpRuntime.AppDomainAppId + ""\n"");
        AppDomain.CurrentDomain.DomainUnload += delegate
        {
            try
            {
                bool loaded = false;
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    loaded |= assembly.GetName().Name == ""Alethic.AspNetCore.SystemWeb.Shim"";

                File.WriteAllText(Path.Combine(data, ""unloaded""), (returned ? ""start-up returned"" : ""start-up running"") + "", "" + (loaded ? ""library loaded"" : ""library not loaded""));
            }
            catch
            {
            }
        };

        HttpRuntime.UnloadAppDomain();
        Thread.Sleep(20000);
        returned = true;
    }
}
";

    /// <summary>
    /// App_Code whose <c>AppInitialize</c> does what <see cref="SelfUnloadingStartUp"/> does in every AppDomain, and adds
    /// a line to <c>App_Data\created</c> for each.
    /// </summary>
    const string AlwaysSelfUnloadingAppInitialize = @"
using System.IO;
using System.Web;

public static class Restart
{
    public static void AppInitialize()
    {
        File.AppendAllText(Path.Combine(HttpRuntime.AppDomainAppPath, ""App_Data"", ""created""), HttpRuntime.AppDomainId + ""\r\n"");
        HttpRuntime.UnloadAppDomain();
    }
}
";

    /// <summary>
    /// App_Code whose <c>AppInitialize</c> does what <see cref="LeavingAppInitialize"/> does in every AppDomain, as
    /// start-up code that changes what ASP.NET watches would, and adds a line to <c>App_Data\created</c> for each.
    /// </summary>
    const string AlwaysLeavingAppInitialize = @"
using System.IO;
using System.Reflection;
using System.Threading;
using System.Web;
using System.Web.Hosting;

public static class Leave
{
    public static void AppInitialize()
    {
        File.AppendAllText(Path.Combine(HttpRuntime.AppDomainAppPath, ""App_Data"", ""created""), HttpRuntime.AppDomainId + ""\r\n"");

        object environment = typeof(HostingEnvironment).GetField(""_theHostingEnvironment"", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        ManualResetEvent locked = new ManualResetEvent(false);
        new Thread(delegate ()
        {
            lock (environment)
            {
                locked.Set();
                HttpRuntime.UnloadAppDomain();
            }
        }).Start();
        locked.WaitOne();
    }
}
";

    [Fact]
    public async Task AspNetCanStopTheAppDomainOnlyOnceItCanTellTheHost()
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            // before the application starts, so its first AppDomain has it
            Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "App_Code"));
            File.WriteAllText(Path.Combine(options.PhysicalPath, "App_Code", "Watch.cs"), WatchingAppInitialize);
        });

        // ASP.NET stops every registered object as soon as a shutdown starts, a deployment's say; a Stop that called
        // the host through a callback not yet wired would end the process
        Assert.Equal("wired", File.ReadAllText(Path.Combine(host.SitePath, "App_Data", "watched")));
    }

    [Fact]
    public async Task AppDomainThatBeganToUnloadWhileCreatedUnloadsPromptly()
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            // before the application starts, so its first AppDomain has it
            Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "App_Code"));
            File.WriteAllText(Path.Combine(options.PhysicalPath, "App_Code", "Unload.cs"), UnloadingAppInitialize);
        });

        // ASP.NET's pass over the registered objects most often begins before the NativeHost could register, and would
        // then wait out its shutdownTimeout, 30 seconds, for one that registered after it began; the AppDomain goes at
        // once, as the library finds it has begun to leave ASP.NET's table, and lets it go before the NativeHost
        // registers, or stops the NativeHost once it has
        var unloaded = Path.Combine(host.SitePath, "App_Data", "unloaded");
        Assert.True(await WaitUntilAsync(() => File.Exists(unloaded), TimeSpan.FromSeconds(15)), "The AppDomain did not unload within 15 seconds.");

        // the next AppDomain serves; a static file, which ASP.NET needn't compile
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/static.html")).StatusCode);
    }

    [Fact]
    public async Task AppDomainThatBeganToUnloadWhileCreatedServesWhileAspNetWaitsOutChanges()
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            // before the application starts, so its first AppDomain has them: ASP.NET then keeps that AppDomain in its
            // table for 6 seconds after it decides to unload it, and stops its registered objects only after that
            SiteHost.WaitOutChanges(options.PhysicalPath, 6);
            Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "App_Code"));
            File.WriteAllText(Path.Combine(options.PhysicalPath, "App_Code", "Unload.cs"), UnloadingAppInitialize);
        });

        // not stopped yet, so it serves, as under IIS
        var first = await host.Client.GetStringAsync("/Echo.aspx");
        Assert.Equal("UnloadAppDomainCalled", Lines.Get(first, "shutdownReason"));

        // then it unloads, and the next serves, under the same app ID
        var unloaded = Path.Combine(host.SitePath, "App_Data", "unloaded");
        Assert.True(await WaitUntilAsync(() => File.Exists(unloaded), TimeSpan.FromSeconds(30)), "The AppDomain did not unload within 30 seconds.");
        var next = await host.Client.GetStringAsync("/Echo.aspx");
        Assert.Equal("None", Lines.Get(next, "shutdownReason"));
        Assert.NotEqual(Lines.Get(first, "appDomain"), Lines.Get(next, "appDomain"));
        Assert.Equal(Lines.Get(first, "appId"), Lines.Get(next, "appId"));
    }

    [Fact]
    public async Task AppDomainThatLeftAspNetsTableWhileCreatedIsReplacedAtOnce()
    {
        // started at once, so the start fails if the attempt counts as a failure
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            // before the application starts, so its first AppDomain has it
            Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "App_Code"));
            File.WriteAllText(Path.Combine(options.PhysicalPath, "App_Code", "Leave.cs"), LeavingAppInitialize);
        });

        // the next AppDomain serves
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/static.html")).StatusCode);

        // the library could no longer find that AppDomain by its app ID to put its NativeHost there: it let it go
        var unloaded = Path.Combine(host.SitePath, "App_Data", "unloaded");
        Assert.True(await WaitUntilAsync(() => File.Exists(unloaded), TimeSpan.FromSeconds(15)), "The AppDomain did not unload within 15 seconds.");
        Assert.Equal("library not loaded", File.ReadAllText(unloaded));
    }

    [Fact]
    public Task AppDomainThatAppInitializeUnloadsIsNeverHandedARequest() => SelfUnloadingAppDomainIsNeverHandedARequestAsync(site =>
    {
        Directory.CreateDirectory(Path.Combine(site, "App_Code"));
        File.WriteAllText(Path.Combine(site, "App_Code", "Restart.cs"), SelfUnloadingStartUp);
    });

    [Fact]
    public Task AppDomainThatAPreApplicationStartMethodUnloadsIsNeverHandedARequest() => SelfUnloadingAppDomainIsNeverHandedARequestAsync(site =>
        CompileIntoBin(site, "Restart", AsPreApplicationStartMethod(SelfUnloadingStartUp)));

    [Fact]
    public Task AppDomainThatUnloadsWhileAppInitializeRunsIsNeverHandedARequest() => SelfUnloadingAppDomainIsNeverHandedARequestAsync(site =>
    {
        Directory.CreateDirectory(Path.Combine(site, "App_Code"));
        File.WriteAllText(Path.Combine(site, "App_Code", "Restart.cs"), LingeringSelfUnloadingStartUp);
    }, unloadedSays: "start-up running, library not loaded");

    [Fact]
    public Task AppDomainThatUnloadsWhileAPreApplicationStartMethodRunsIsNeverHandedARequest() => SelfUnloadingAppDomainIsNeverHandedARequestAsync(site =>
        CompileIntoBin(site, "Restart", AsPreApplicationStartMethod(LingeringSelfUnloadingStartUp)), unloadedSays: "start-up running, library not loaded");

    /// <summary>
    /// Serves a copy of the site whose first AppDomain, created for a burst of requests, shuts itself down as it is
    /// created, by start-up code that <paramref name="setUp"/> puts in the copy; and checks that the library lets that
    /// AppDomain go, once, that the next serves every request, and that the first unloads at once, with
    /// <c>App_Data\unloaded</c> saying <paramref name="unloadedSays"/> if that is given.
    /// </summary>
    static async Task SelfUnloadingAppDomainIsNeverHandedARequestAsync(Action<string> setUp, string? unloadedSays = null)
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            // before the application starts, so its first AppDomain has it; and that one created for the requests below
            options.StartImmediately = false;
            setUp(options.PhysicalPath);
        });

        // ASP.NET keeps that AppDomain in its table until it unloads, and would answer what reached it with 503; or it has
        // unloaded before ASP.NET could put it there: either way the requests go to the next AppDomain, which serves them
        // all, under the same app ID
        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => host.Client.GetAsync("/Echo.aspx")));
        var statuses = string.Join(", ", responses.Select(response => (int)response.StatusCode));
        Assert.True(responses.All(response => response.StatusCode == HttpStatusCode.OK), $"Statuses: {statuses}.");

        var first = File.ReadAllText(Path.Combine(host.SitePath, "App_Data", "created"));
        foreach (var response in responses)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.NotEqual(Lines.Get(first, "appDomain"), Lines.Get(text, "appDomain"));
            Assert.Equal(Lines.Get(first, "appId"), Lines.Get(text, "appId"));
        }

        // the library let it go, once, which is no failure; and released no ISAPIRuntime it never had, should CreateObject
        // have thrown
        Assert.Single(host.Log.Entries, entry => entry.StartsWith("Information Alethic.AspNetCore.SystemWeb.Shim: ", StringComparison.Ordinal) && entry.Contains(" began to unload while it was created, and was let go."));
        Assert.DoesNotContain(host.Log.Entries, entry => entry.Contains("Unregistering the ISAPIRuntime"));

        // and it unloads at once, not after ASP.NET has waited out its shutdownTimeout for a NativeHost it never stopped,
        // nor with one ASP.NET stops only as the AppDomain unloads
        var unloaded = Path.Combine(host.SitePath, "App_Data", "unloaded");
        Assert.True(await WaitUntilAsync(() => File.Exists(unloaded), TimeSpan.FromSeconds(15)), "The AppDomain did not unload within 15 seconds.");
        if (unloadedSays != null)
            Assert.Equal(unloadedSays, File.ReadAllText(unloaded));

        Assert.DoesNotContain(LogCapture.EntriesFor(host.Log.AppId), entry => entry.Contains(", immediately"));
        Assert.DoesNotContain(host.Log.Entries, entry => entry.Contains("requests get 503"));
    }

    [Fact]
    public async Task AppDomainsThatEachLeaveAspNetsTableWhileCreatedAreFewAndThen503()
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            // before the application starts, so every AppDomain has it; and the first created for a request
            options.StartImmediately = false;
            Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "App_Code"));
            File.WriteAllText(Path.Combine(options.PhysicalPath, "App_Code", "Leave.cs"), AlwaysLeavingAppInitialize);
        });

        // each AppDomain is let go as it is created, and the next created at once; a few in a row, and the request gets
        // 503, rather than another attempt every moment for as long as it might wait
        var created = Path.Combine(host.SitePath, "App_Data", "created");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.Client.GetAsync("/static.html")).StatusCode);
        Assert.Equal(3, File.ReadAllLines(created).Length);
        Assert.Contains(host.Log.Entries, entry => entry.StartsWith("Warning", StringComparison.Ordinal) && entry.Contains("began to unload as it was created 3 times in a row"));

        // and for a while the next requests get 503 at once, as another attempt would most likely cost an AppDomain for
        // nothing
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.Client.GetAsync("/static.html")).StatusCode);
        Assert.Equal(3, File.ReadAllLines(created).Length);
    }

    /// <summary>
    /// With <c>StartImmediately</c>, the default, they fail the host's start instead: one that has started is to have its
    /// application's AppDomain.
    /// </summary>
    [Fact]
    public async Task AppDomainsThatEachLeaveAspNetsTableWhileCreatedFailTheStart()
    {
        // of its own, as a failed start deletes the host's
        var site = SiteHost.CopySite();
        try
        {
            Directory.CreateDirectory(Path.Combine(site, "App_Code"));
            File.WriteAllText(Path.Combine(site, "App_Code", "Leave.cs"), AlwaysLeavingAppInitialize);

            var log = new LogCapture();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SiteHost.StartAsync((app, _) => app.MapSystemWeb("/", site), log: log));
            Assert.Contains("began to unload as it was created 3 times in a row", error.Message);
            Assert.Equal(3, File.ReadAllLines(Path.Combine(site, "App_Data", "created")).Length);

            // the log has it as an error, and says nothing of what becomes of requests: none ever reaches the application
            Assert.Single(log.Records, record => record.Level == LogLevel.Error && record.Exception == error);
            Assert.DoesNotContain(log.Records, record => record.Category == ApplicationLog.Category && record.Message.Contains("requests"));
        }
        finally
        {
            SiteHost.Delete(site);
        }
    }

    [Fact]
    public async Task AppDomainsThatEachUnloadThemselvesWhileCreatedAreFewAndThen503()
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            // before the application starts, so every AppDomain has it; and the first created for a request
            options.StartImmediately = false;
            Directory.CreateDirectory(Path.Combine(options.PhysicalPath, "App_Code"));
            File.WriteAllText(Path.Combine(options.PhysicalPath, "App_Code", "Restart.cs"), AlwaysSelfUnloadingAppInitialize);
        });

        // each AppDomain stays in ASP.NET's table until it unloads, or has unloaded before CreateObject returns, on a busy
        // machine say, and is let go; the next is created once it has unloaded, a few in a row, and then the request gets
        // 503, none of them having been handed a request
        var created = Path.Combine(host.SitePath, "App_Data", "created");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.Client.GetAsync("/static.html")).StatusCode);
        Assert.Equal(3, File.ReadAllLines(created).Length);
        Assert.Contains(host.Log.Entries, entry => entry.StartsWith("Warning", StringComparison.Ordinal) && entry.Contains("began to unload as it was created 3 times in a row"));
        Assert.DoesNotContain(LogCapture.EntriesFor(host.Log.AppId), entry => entry.Contains(" up for "));

        // and for a while the next requests get 503 at once
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.Client.GetAsync("/static.html")).StatusCode);
        Assert.Equal(3, File.ReadAllLines(created).Length);
    }

    /// <summary>
    /// <paramref name="source"/>, whose <c>Restart.AppInitialize</c> a <c>PreApplicationStartMethod</c> then names.
    /// </summary>
    static string AsPreApplicationStartMethod(string source) => source.Replace("public static class Restart", "[assembly: PreApplicationStartMethod(typeof(Restart), \"AppInitialize\")]\r\n\r\npublic static class Restart");

    /// <summary>
    /// Compiles <paramref name="source"/> into <c>bin\</c><paramref name="name"/><c>.dll</c> in a copy of the test site,
    /// with the .NET Framework's own C# compiler, the one ASP.NET compiles App_Code with. For an application not yet
    /// started, so its first AppDomain loads it.
    /// </summary>
    static void CompileIntoBin(string site, string name, string source)
    {
        var compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
        var file = Path.Combine(site, "App_Data", name + ".cs");
        File.WriteAllText(file, source);
        Directory.CreateDirectory(Path.Combine(site, "bin"));

        var start = new ProcessStartInfo(compiler, $"/nologo /target:library /reference:System.Web.dll /out:\"{Path.Combine(site, "bin", name + ".dll")}\" \"{file}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"Compiling {name} failed: {output}");
    }

    /// <summary>
    /// Waits for <paramref name="condition"/>, up to <paramref name="timeout"/>; returns whether it came true.
    /// </summary>
    static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > timeout)
                return false;

            await Task.Delay(50);
        }

        return true;
    }

}
