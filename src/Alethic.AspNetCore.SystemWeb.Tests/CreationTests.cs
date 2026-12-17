using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// An AppDomain that ASP.NET could stop, or begins to, while it is being created. Each test has its own copy, with
/// App_Code that ASP.NET runs while it creates the AppDomain.
/// </summary>
public sealed class CreationTests
{

    /// <summary>
    /// App_Code whose <c>AppInitialize</c>, which ASP.NET calls while it creates the AppDomain and before it creates
    /// the library's <c>NativeHost</c> there, starts a thread that watches ASP.NET's registered objects. When the
    /// <c>NativeHost</c> appears among them, the thread writes to <c>App_Data\watched</c> whether the callback its
    /// <c>Stop</c> calls into the host was wired by then: <c>wired</c>, <c>not wired</c>, or what went wrong.
    /// </summary>
    const string WatchingAppInitialize = @"
using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Web;
using System.Web.Hosting;

public static class Watch
{
    public static void AppInitialize()
    {
        string data = Path.Combine(HttpRuntime.AppDomainAppPath, ""App_Data"");
        try
        {
            BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            object environment = typeof(HostingEnvironment).GetField(""_theHostingEnvironment"", flags).GetValue(null);
            FieldInfo registered = typeof(HostingEnvironment).GetField(""_registeredObjects"", flags);
            FieldInfo hostStopping = Type.GetType(""Alethic.AspNetCore.SystemWeb.Shim.Interop.HostCallbacks, Alethic.AspNetCore.SystemWeb.Shim"", true).GetField(""hostStopping"", flags);

            // read once now, so that the read that counts takes no time to set up
            hostStopping.GetValue(null);

            Thread watcher = new Thread(delegate ()
            {
                string outcome = ""timed out"";
                try
                {
                    int seen = 0;
                    DateTime until = DateTime.UtcNow.AddSeconds(30);
                    while (DateTime.UtcNow < until)
                    {
                        // without the lock until the count changes, so as not to hold up ASP.NET
                        Hashtable objects = (Hashtable)registered.GetValue(environment);
                        if (objects.Count != seen)
                        {
                            bool found = false;
                            lock (environment)
                            {
                                seen = objects.Count;
                                foreach (object o in objects.Keys)
                                    found |= o.GetType().FullName == ""Alethic.AspNetCore.SystemWeb.Shim.NativeHost"";
                            }

                            if (found)
                            {
                                outcome = (IntPtr)hostStopping.GetValue(null) != IntPtr.Zero ? ""wired"" : ""not wired"";
                                break;
                            }
                        }

                        Thread.Yield();
                    }
                }
                catch (Exception e)
                {
                    outcome = e.ToString();
                }

                Write(data, outcome);
            });
            watcher.IsBackground = true;
            watcher.Start();
        }
        catch (Exception e)
        {
            Write(data, e.ToString());
        }
    }

    static void Write(string data, string outcome)
    {
        File.WriteAllText(Path.Combine(data, ""watched.tmp""), outcome);
        File.Move(Path.Combine(data, ""watched.tmp""), Path.Combine(data, ""watched""));
    }
}
";

    /// <summary>
    /// App_Code whose <c>AppInitialize</c>, in the site's first AppDomain only, starts a shutdown while ASP.NET creates
    /// the AppDomain, as a deployment's change to <c>bin</c> would; ASP.NET goes ahead with it once the AppDomain is
    /// created. It also registers an object that holds up ASP.NET's pass over the registered objects by a second, so
    /// that the pass has ended only after the library's <c>NativeHost</c> has registered. <c>App_Data\unloaded</c>
    /// follows when that AppDomain unloads.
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
        var watched = Path.Combine(host.SitePath, "App_Data", "watched");
        Assert.True(await WaitUntilAsync(() => File.Exists(watched), TimeSpan.FromSeconds(60)), "The watcher wrote nothing within 60 seconds.");
        Assert.Equal("wired", File.ReadAllText(watched));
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

        // ASP.NET's pass over the registered objects most often begins before the NativeHost has registered, and would
        // then wait out its shutdownTimeout, 30 seconds, for it to go; it goes at once, as it finds the shutdown under
        // way when it registers
        var unloaded = Path.Combine(host.SitePath, "App_Data", "unloaded");
        Assert.True(await WaitUntilAsync(() => File.Exists(unloaded), TimeSpan.FromSeconds(15)), "The AppDomain did not unload within 15 seconds.");

        // the next AppDomain serves; a static file, which ASP.NET needn't compile
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/static.html")).StatusCode);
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
