using System;
using System.IO;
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
    /// Whether the application is offline in this AppDomain: ASP.NET has found <c>App_Offline.htm</c> in its folder, and answers
    /// every request with that. ASP.NET looks for it once, at the AppDomain's first request. If none has come yet, and the file
    /// is there, this has ASP.NET look now, rather than go by the file itself: what it finds then holds for every request to
    /// come, though the file may be gone by the first.
    /// </summary>
    public static bool? IsOffline()
    {
        try
        {
            var runtime = typeof(HttpRuntime).GetField("_theRuntime", NonPublicStatic)?.GetValue(null);
            var content = typeof(HttpRuntime).GetField("_appOfflineMessage", NonPublicInstance);
            if (runtime == null || content == null)
                return null;

            // only if it is there, as ASP.NET otherwise goes on to the rest of what it leaves until the first request, which may
            // run code of the application's: it makes objects of types that web.config names
            if (content.GetValue(runtime) == null && File.Exists(Path.Combine(HttpRuntime.AppDomainAppPath, "App_Offline.htm")))
                InitializeForRequests(runtime);

            return content.GetValue(runtime) != null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Has ASP.NET do what it leaves until the AppDomain's first request, and does once, unless it has: finish initializing the
    /// application, which begins with a look for <c>App_Offline.htm</c>. It asks for a request's context, but goes by nothing in
    /// it.
    /// </summary>
    static void InitializeForRequests(object runtime)
    {
        try
        {
            var context = new HttpContext(new SimpleWorkerRequest("", "", TextWriter.Null));
            typeof(HttpRuntime).GetMethod("EnsureFirstRequestInit", NonPublicInstance, null, [typeof(HttpContext)], null)?.Invoke(runtime, [context]);
        }
        catch (TargetInvocationException)
        {
            // what it found, App_Offline.htm say: ASP.NET keeps it, and answers every request with it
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
