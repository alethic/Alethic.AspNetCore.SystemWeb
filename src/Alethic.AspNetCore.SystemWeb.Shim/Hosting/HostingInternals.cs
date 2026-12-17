using System;
using System.Reflection;
using System.Web;
using System.Web.Hosting;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// What ASP.NET knows about the current AppDomain and does not make public, read by reflection: the System.Web of .NET
/// Framework 4.8 no longer changes. Each returns <c>null</c> if it cannot tell, and throws nothing.
/// </summary>
static class HostingInternals
{

    const BindingFlags NonPublicStatic = BindingFlags.NonPublic | BindingFlags.Static;
    const BindingFlags NonPublicInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    /// <summary>
    /// Processes a request at once, where <see cref="HttpRuntime.ProcessRequest"/> first has it wait in a queue of ASP.NET's
    /// while too few of the thread pool's threads are free: the method that queue hands its requests to.
    /// </summary>
    public static Action<HttpWorkerRequest>? ProcessRequestNow { get; } = FindProcessRequestNow();

    static Action<HttpWorkerRequest>? FindProcessRequestNow()
    {
        try
        {
            var method = typeof(HttpRuntime).GetMethod("ProcessRequestNow", NonPublicStatic, null, [typeof(HttpWorkerRequest)], null);
            return method != null ? (Action<HttpWorkerRequest>)Delegate.CreateDelegate(typeof(Action<HttpWorkerRequest>), method) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Whether ASP.NET has begun to take this AppDomain out of ApplicationManager's table: HostingEnvironment's own
    /// record, which it sets as a shutdown gets under way, once it has waited out file changes, and before it queues its
    /// pass over the registered objects. Read under HostingEnvironment's lock, which registering an object takes too, so
    /// <c>false</c> read after an object has registered means that pass, if it comes, finds the object. Not the table
    /// itself, which keeps an AppDomain until it unloads if its shutdown began on the thread creating it, inside
    /// <c>HostingEnvironment.Initialize</c>: ASP.NET then takes the AppDomain out before it has put it in.
    /// </summary>
    public static bool? HasLeftAppManagerTable()
    {
        try
        {
            var environment = typeof(HostingEnvironment).GetField("_theHostingEnvironment", NonPublicStatic)?.GetValue(null);
            var removed = typeof(HostingEnvironment).GetField("_removedFromAppManager", NonPublicInstance);
            if (environment == null || removed == null)
                return null;

            lock (environment)
                return removed.GetValue(environment) as bool?;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Whether ASP.NET failed to initialize this AppDomain's hosting, mostly on the application's configuration: a
    /// <c>web.config</c> that does not parse, say. Unlike after other initialization errors, which it keeps for a while,
    /// ASP.NET then unloads the AppDomain as soon as it has answered a request with the error.
    /// </summary>
    public static bool? HostingInitFailed()
    {
        try
        {
            return typeof(HttpRuntime).GetProperty("HostingInitFailed", NonPublicStatic)?.GetValue(null, null) as bool?;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Whether ASP.NET could not initialize the application in this AppDomain, which it may have found at the AppDomain's
    /// first request only. It answers every request with the error, or with <c>App_Offline.htm</c>, which it treats as one.
    /// </summary>
    public static bool? InitializationFailed()
    {
        try
        {
            var error = typeof(HttpRuntime).GetProperty("InitializationException", NonPublicStatic);
            return error != null ? error.GetValue(null, null) != null : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Whether it was the application's <c>Application_Start</c> that had ASP.NET begin to unload this AppDomain, as one that
    /// can't do without what failed may: ASP.NET runs it once, so the application would never have started here. By the stack
    /// that HostingEnvironment keeps of what began it. The method looked for there has a <c>try</c> in it, so the runtime
    /// never leaves it out.
    /// </summary>
    public static bool? StartAskedToUnload()
    {
        try
        {
            var environment = typeof(HostingEnvironment).GetField("_theHostingEnvironment", NonPublicStatic)?.GetValue(null);
            var stack = typeof(HostingEnvironment).GetField("_shutDownStack", NonPublicInstance);
            return environment != null ? (stack?.GetValue(environment) as string)?.Contains("System.Web.HttpApplicationFactory.EnsureAppStartCalled(") : null;
        }
        catch
        {
            return null;
        }
    }

}
