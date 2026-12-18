using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Web;
using System.Web.Caching;
using System.Web.Configuration;
using System.Web.Hosting;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// What ASP.NET does about changes to the files of this AppDomain's application.
/// </summary>
static class FileChanges
{

    /// <summary>
    /// System.Web's <c>FileChangesMonitor</c>, disabled: what <c>fcnMode="Disabled"</c> has it be from the start.
    /// </summary>
    const int Disabled = 1;

    /// <summary>
    /// How often <see cref="EndWait"/> ends the wait again.
    /// </summary>
    static readonly TimeSpan EndWaitInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// How much longer than ASP.NET waits at most <see cref="EndWait"/> goes on ending the wait: ASP.NET counts from when it
    /// starts to wait, on the thread that starts unloading the AppDomain, which may be a moment after.
    /// </summary>
    static readonly TimeSpan EndWaitSlack = TimeSpan.FromSeconds(5);

    static volatile bool unwatched;

    /// <summary>
    /// Whether ASP.NET isn't told of changes to the application's files: it doesn't watch them, or has stopped.
    /// </summary>
    public static bool Unwatched => unwatched;

    /// <summary>
    /// Whether ASP.NET has decided to unload the AppDomain, though it may wait before it does, for other changes to follow
    /// say (<c>httpRuntime</c>'s <c>waitChangeNotification</c>).
    /// </summary>
    public static bool IsGoing => (bool)Internals.Property(typeof(HostingEnvironment), "ShutdownInitiated").GetValue(null);

    /// <summary>
    /// Ends that wait, if there is one, and any other until ASP.NET has taken the AppDomain out of ApplicationManager's table,
    /// which it does once it has waited, or until it could be waiting no longer: ASP.NET looks every quarter of a second at
    /// how long ago the last change was. A change it is being told of at this moment may only now get to say so, and have it
    /// wait as long again, on whichever thread starts unloading the AppDomain: the caller's, or the change's own. Throws
    /// nothing.
    /// </summary>
    public static void EndWait()
    {
        TryEndWait();

        // nothing to go on ending if ASP.NET waits for no changes, as by default, or is done with the AppDomain
        var longest = LongestWait();
        if (longest == TimeSpan.Zero || HostingInternals.HasLeftAppManagerTable() != false)
            return;

        try
        {
            new Thread(() => EndWaitUntilLeft(longest + EndWaitSlack)) { IsBackground = true, Name = "Ending ASP.NET's wait for file changes" }.Start();
        }
        catch
        {
            // a change ASP.NET is being told of at this moment is waited out, as it would have been
        }
    }

    /// <summary>
    /// Ends the wait every <see cref="EndWaitInterval"/>, until the AppDomain has left ApplicationManager's table, or unloads,
    /// or for <paramref name="limit"/>: past that, ASP.NET has stopped waiting by itself, and the AppDomain stays for some
    /// other reason. Throws nothing, as it runs on a thread of its own, which an exception would end the process from.
    /// </summary>
    static void EndWaitUntilLeft(TimeSpan limit)
    {
        try
        {
            var stopwatch = Stopwatch.StartNew();
            while (HostingInternals.HasLeftAppManagerTable() == false && stopwatch.Elapsed < limit)
            {
                Thread.Sleep(EndWaitInterval);
                TryEndWait();
            }
        }
        catch
        {
            // the AppDomain unloading
        }
    }

    /// <summary>
    /// The longest ASP.NET waits for changes, counted from when it starts to: <c>httpRuntime</c>'s
    /// <c>maxWaitChangeNotification</c>, or nothing if that or <c>waitChangeNotification</c> is 0, as by default. Read as
    /// ASP.NET reads them, from the last of the application's configuration that could be read; if even that can't be, ASP.NET
    /// doesn't wait.
    /// </summary>
    static TimeSpan LongestWait()
    {
        try
        {
            var config = Internals.Type("System.Web.Configuration.RuntimeConfig");
            var runtime = (HttpRuntimeSection)Internals.Property(config, "HttpRuntime").GetValue(Internals.Invoke(Internals.Method(config, "GetAppLKGConfig"), null));
            return runtime.WaitChangeNotification == 0 || runtime.MaxWaitChangeNotification == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(runtime.MaxWaitChangeNotification);
        }
        catch
        {
            return TimeSpan.Zero;
        }
    }

    static void TryEndWait()
    {
        try
        {
            Internals.Property(typeof(HttpRuntime), "LastShutdownAttemptTime").SetValue(Internals.Field(typeof(HttpRuntime), "_theRuntime").GetValue(null), DateTime.MinValue);
        }
        catch
        {
            // it ends by itself, once there have been no changes for as long as ASP.NET is to wait
        }
    }

    /// <summary>
    /// Leaves it to ASP.NET what a change does. A site may have it watch no files, with <c>fcnMode="Disabled"</c> in
    /// <c>web.config</c>; its output cache then looks at them. Called before the application's first request, as
    /// <see cref="CheckCachedFiles"/> is.
    /// </summary>
    /// <param name="mayStop">
    /// Whether <see cref="StopWatching"/> may follow, while the application serves, once ASP.NET has decided to unload the
    /// AppDomain. ASP.NET then acts on no other change from that decision on.
    /// </param>
    public static void Heed(bool mayStop)
    {
        var monitor = Monitor();
        if (monitor != null && Internals.Field(monitor.GetType(), "_FCNMode").GetValue(monitor).Equals(Disabled))
            unwatched = true;

        if (unwatched || mayStop)
            CheckCachedFiles();
        if (mayStop)
            ChangeQueue.Install();
    }

    /// <summary>
    /// Has ASP.NET ignore changes from now on, whatever <c>web.config</c>'s <c>fcnMode</c> says, and returns whether it does.
    /// It doesn't if it has already decided to unload the AppDomain, for a change it saw as this came up, say: then that
    /// one goes as ASP.NET has it go, serving until it does, and the next ignores changes. Called before the application's
    /// first request, as <see cref="CheckCachedFiles"/> is.
    /// </summary>
    public static bool Ignore()
    {
        if (IsGoing)
            return false;

        try
        {
            StopWatching();
        }
        catch when (IsGoing)
        {
            // since a moment ago: ASP.NET stops watching as the AppDomain goes, and one Stop trips over another
            return false;
        }

        CompileWithoutUnloading();
        CheckCachedFiles();
        return true;
    }

    /// <summary>
    /// Has ASP.NET stop watching the application's files, so that no change to them starts unloading the AppDomain, and what
    /// ASP.NET has compiled stays as it is. What its output cache has of the files, <see cref="CheckCachedFiles"/> is for.
    /// </summary>
    public static void StopWatching()
    {
        unwatched = true;

        var monitor = Monitor();
        if (monitor == null)
            return;

        // What tells of a folder deleted, which many an Application_Start finds in this field and stops, as only so does
        // ASP.NET ignore one. Stop takes it from there, and it was never made if nothing was watched: it stays, doing nothing
        var folders = Internals.Field(monitor.GetType(), "_dirMonSubdirs");
        var watcher = folders.GetValue(monitor) ?? Activator.CreateInstance(folders.FieldType, BindingFlags.NonPublic | BindingFlags.Instance, null, [HttpRuntime.AppDomainAppPath, Disabled], null);

        // Stop waits for what it is being told of a change at this moment. Stopped, it would take a file it is asked to
        // watch for one that isn't there; disabled, it says what the file is, and doesn't watch it
        Internals.Invoke(Internals.Method(monitor.GetType(), "Stop"), monitor);
        Internals.Field(monitor.GetType(), "_FCNMode").SetValue(monitor, Disabled);
        folders.SetValue(monitor, watcher);
    }

    /// <summary>
    /// Takes from ASP.NET its compiler's reasons to unload the AppDomain, which need no change it is told of. What it compiled
    /// before the process started it looks at when that is first asked for, and, out of date, compiles anew, and all that went
    /// into the same assembly with it, in use or not.
    /// </summary>
    static void CompileWithoutUnloading()
    {
        // so many assemblies compiled anew while in use (compilation's numRecompilesBeforeAppRestart). It counts up to this
        // number, and never finds it
        Internals.Field(Internals.Type("System.Web.Compilation.DiskBuildResultCache"), "s_maxRecompilations").SetValue(null, 0);

        // and one that has a service in it, a .svc file's, when ASP.NET drops what it has of the service along with the rest.
        // There is nothing to drop if it couldn't initialize the application
        var manager = Internals.Type("System.Web.Compilation.BuildManager");
        var cache = Internals.Field(manager, "_memoryCache").GetValue(Internals.Field(manager, "_theBuildManager").GetValue(null));
        if (cache == null)
            return;

        var isService = Internals.Property(Internals.Type("System.Web.Compilation.BuildResult"), "ShutdownAppDomainOnChange");
        var onRemoved = (CacheItemRemovedCallback)Internals.Method(cache.GetType(), "OnCacheItemRemoved", typeof(string), typeof(object), typeof(CacheItemRemovedReason)).CreateDelegate(typeof(CacheItemRemovedCallback), cache);
        Internals.Field(cache.GetType(), "_onRemoveCallback").SetValue(cache, new CacheItemRemovedCallback((key, result, reason) =>
        {
            if (!(bool)isService.GetValue(result))
                onRemoved(key, result, reason);
        }));
    }

    /// <summary>
    /// Has ASP.NET's output cache look at the files of a response before it sends the response again, while nothing tells it
    /// of a change to them: see <see cref="UnwatchedFilesModule"/>. Called before the host's first request, as each of the
    /// application's instances has the modules it was made with.
    /// </summary>
    static void CheckCachedFiles()
    {
        // ASP.NET takes on no more modules once it has had a request, which the application's start-up code may have made,
        // to warm up say
        var modules = Internals.Field(typeof(HttpApplication), "_dynamicModuleRegistry").GetValue(null);
        var closed = Internals.Field(modules.GetType(), "_entriesReadonly");
        var hadRequest = (bool)closed.GetValue(modules);
        closed.SetValue(modules, false);

        // not RegisterModule, which web.config's allowDynamicModuleRegistration can refuse. ASP.NET keeps the module's name,
        // and looks that up for each of the application's instances
        Internals.Invoke(Internals.Method(typeof(HttpApplication), "RegisterModuleInternal", typeof(Type)), null, OwnAssembly.ByAlias(typeof(UnwatchedFilesModule)));
        closed.SetValue(modules, hadRequest);

        // the next request would get the instance that one was given, which has no such module
        if (hadRequest)
            Internals.Invoke(Internals.Method(Internals.Type("System.Web.HttpApplicationFactory"), "TrimApplicationInstances", typeof(bool)), null, true);
    }

    /// <summary>
    /// What watches the files. There is none if HttpRuntime itself couldn't start, whose AppDomain answers its requests with
    /// the error, and goes.
    /// </summary>
    static object? Monitor() => Internals.Property(typeof(HttpRuntime), "FileChangesMonitor").GetValue(null);

}
