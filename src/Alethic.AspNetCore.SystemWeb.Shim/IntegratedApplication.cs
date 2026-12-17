using System;
using System.Collections.Generic;
using System.Configuration;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Web;
using System.Web.Configuration;
using System.Web.Hosting;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// Runs an application in the AppDomain of its .NET Framework host, the default one, rather than in one that ASP.NET
/// creates for it: the process then has no other, and never recycles. ASP.NET has no public way to do that. <c>ApplicationManager</c> makes an AppDomain, gives
/// it the data System.Web reads its own identity from, and initializes a <see cref="HostingEnvironment"/> in it; this
/// does the rest to the AppDomain that is there, through System.Web's and the runtime's own internals, as the .NET
/// Framework 4.8 they are in no longer changes.
/// </summary>
/// <remarks>
/// The default AppDomain can't unload, and ASP.NET, which ends every shutdown by unloading its AppDomain, tries again
/// for ever if that fails. So that last step is replaced by <see cref="Unload"/>, which ends the application as an unload
/// would and leaves the AppDomain. And file changes are not watched, so no change starts a shutdown.
/// </remarks>
static unsafe class IntegratedApplication
{

    const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
    const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;

    static readonly Assembly SystemWeb = typeof(HttpRuntime).Assembly;

    static int started;
    static long token;

    // the AppDomain's DomainUnload handlers from before the application, which are the host's
    static Delegate[] hostHandlers = Array.Empty<Delegate>();

    /// <summary>
    /// Starts the application, once per process, and publishes its entry points into the host table. Returns one of the
    /// codes <see cref="NativeBridgeTable.StartIntegrated"/> lists; the host hears
    /// <see cref="NativeBridgeTable.HostUnloaded"/> once the application has ended.
    /// </summary>
    public static int Start(string id, string virtualPath, string physicalPath, IntPtr bridge, IntPtr hostTable, out NativeHost host)
    {
        var domain = AppDomain.CurrentDomain;
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("A process runs one integrated application, once, and it already has.");
        if (domain.GetData(".appDomain") != null)
            throw new InvalidOperationException($"This AppDomain already hosts the ASP.NET application {domain.GetData(".appId")}.");

        token = ((NativeHostTable*)hostTable)->Token;
        hostHandlers = DomainUnloadHandlers();

        var configuration = new SiteConfiguration(physicalPath);

        // which ASP.NET names the folder for its compiled output by: by the host's executable, two applications served by
        // the same one would share it
        domain.SetData("APP_NAME", HashName(id, physicalPath));

        Identify(id, virtualPath, physicalPath);
        Apply(configuration);
        ForgetConfiguration();
        if (configuration.UseTaskFriendlySynchronizationContext)
            SetAppDomainManager();

        Initialize(id, virtualPath, physicalPath, configuration.Error);

        host = new NativeHost();
        return host.Attach((long)bridge, (long)hostTable, false);
    }

    /// <summary>
    /// The name <c>ApplicationManager</c> gives an application's AppDomain, by which ASP.NET finds what it compiled for
    /// the application before: so this application finds what it compiled in an AppDomain of its own too.
    /// </summary>
    static string HashName(string id, string physicalPath)
    {
        var hash = SystemWeb.GetType("System.Web.Util.StringUtil", true).GetMethod("GetStringHashCode", Static, null, new[] { typeof(string) }, null) ?? throw Missing("StringUtil.GetStringHashCode");
        return ((int)hash.Invoke(null, new object[] { id.ToLowerInvariant() + physicalPath.ToLowerInvariant() })).ToString("x", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Gives the AppDomain what System.Web, in any AppDomain, reads to learn that it hosts an application, and which.
    /// </summary>
    static void Identify(string id, string virtualPath, string physicalPath)
    {
        var domain = AppDomain.CurrentDomain;
        domain.SetData(".appDomain", "*");
        domain.SetData(".appId", id);
        domain.SetData(".appPath", physicalPath);
        domain.SetData(".appVPath", virtualPath);
        domain.SetData(".domainId", id + "-1-" + DateTime.UtcNow.ToFileTime().ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Applies what <c>ApplicationManager</c> reads from <c>web.config</c> for the AppDomain it makes.
    /// </summary>
    static void Apply(SiteConfiguration configuration)
    {
        var domain = AppDomain.CurrentDomain;
        if (configuration.TargetFramework != null)
            domain.SetData("ASPNET_TARGETFRAMEWORK", configuration.TargetFramework);
        if (configuration.DefaultRegexMatchTimeout != null)
            domain.SetData("REGEX_DEFAULT_MATCH_TIMEOUT", configuration.DefaultRegexMatchTimeout.Value);
        foreach (var setting in configuration.Switches)
            AppContext.SetSwitch(setting.Key, setting.Value);
    }

    /// <summary>
    /// Has <see cref="ConfigurationManager"/> start over, if the host has used it: it reads one configuration in an
    /// AppDomain, and refuses ASP.NET's once it has read another.
    /// </summary>
    static void ForgetConfiguration()
    {
        var state = typeof(ConfigurationManager).GetField("s_initState", Static) ?? throw Missing("ConfigurationManager.s_initState");
        var notStarted = Enum.ToObject(state.FieldType, 0);
        if (state.GetValue(null).Equals(notStarted))
            return;

        (typeof(ConfigurationManager).GetField("s_configSystem", Static) ?? throw Missing("ConfigurationManager.s_configSystem")).SetValue(null, null);
        (typeof(ConfigurationManager).GetField("s_initError", Static) ?? throw Missing("ConfigurationManager.s_initError")).SetValue(null, null);
        state.SetValue(null, notStarted);
        HostCallbacks.Log(HostCallbacks.Debug, "The host had read its .NET Framework configuration file; ConfigurationManager reads the application's web.config from now on.");
    }

    /// <summary>
    /// Gives the AppDomain the manager ASP.NET gives its own from .NET Framework 4.5 on, which keeps a request's
    /// principal and culture over an <c>await</c>. A host that has one of its own keeps it.
    /// </summary>
    static void SetAppDomainManager()
    {
        if (AppDomain.CurrentDomain.DomainManager != null)
        {
            HostCallbacks.Log(HostCallbacks.Warning, $"The process has an AppDomainManager, {AppDomain.CurrentDomain.DomainManager.GetType()}, so ASP.NET's isn't used: what a request sets Thread.CurrentPrincipal to may not last over an await.");
            return;
        }

        var type = SystemWeb.GetType("System.Web.Hosting.ApplicationManager+AspNetAppDomainManager", true).GetMethod("GetAspNetAppDomainManagerType", Static) ?? throw Missing("AspNetAppDomainManager.GetAspNetAppDomainManagerType");
        var manager = Activator.CreateInstance((Type)type.Invoke(null, new object[] { true, false }), true);
        (typeof(AppDomain).GetField("_domainManager", Instance) ?? throw Missing("AppDomain._domainManager")).SetValue(AppDomain.CurrentDomain, manager);
    }

    /// <summary>
    /// Initializes ASP.NET for the application. What fails for the application's own reasons doesn't throw: ASP.NET keeps
    /// the error, as in an AppDomain it creates, for <see cref="HostingEnvironment.InitializationException"/> and for the
    /// application's requests.
    /// </summary>
    static void Initialize(string id, string virtualPath, string physicalPath, Exception? error)
    {
        var parameters = Activator.CreateInstance(SystemWeb.GetType("System.Web.Hosting.HostingEnvironmentParameters", true), true);
        (parameters.GetType().GetProperty("FcnMode", Instance) ?? throw Missing("HostingEnvironmentParameters.FcnMode")).SetValue(parameters, FcnMode.Disabled);

        // before HttpRuntime starts, which makes its file watcher then, by these
        var environment = new HostingEnvironment();
        (typeof(HostingEnvironment).GetField("_hostingParameters", Instance) ?? throw Missing("HostingEnvironment._hostingParameters")).SetValue(environment, parameters);
        RuntimeHelpers.RunClassConstructor(typeof(HttpRuntime).TypeHandle);
        if (HttpRuntime.AppDomainAppId != id)
            throw new InvalidOperationException("System.Web was used in the host before the application was mapped, and has started without it. Map the application before the host uses anything in System.Web.");

        // before anything of the application's runs, which may shut it down
        var runtime = (typeof(HttpRuntime).GetField("_theRuntime", Static) ?? throw Missing("HttpRuntime._theRuntime")).GetValue(null);
        (typeof(HttpRuntime).GetField("_appDomainUnloadallback", Instance) ?? throw Missing("HttpRuntime._appDomainUnloadallback")).SetValue(runtime, new WaitCallback(_ => Unload(runtime)));

        HostAssemblies.Reference();

        var path = SystemWeb.GetType("System.Web.VirtualPath", true).GetMethod("Create", Static, null, new[] { typeof(string) }, null) ?? throw Missing("VirtualPath.Create");
        var host = (IApplicationHost)Activator.CreateInstance(SystemWeb.GetType("System.Web.Hosting.SimpleApplicationHost", true), Instance, null, new[] { path.Invoke(null, new object[] { virtualPath }), physicalPath }, null);

        var initialize = typeof(HostingEnvironment).GetMethods(Instance).FirstOrDefault(m => m.Name == "Initialize" && m.GetParameters().Length == 6) ?? throw Missing("HostingEnvironment.Initialize");
        Invoke(initialize, environment, ApplicationManager.GetApplicationManager(), host, host.GetConfigMapPathFactory(), parameters, null, error);
    }

    /// <summary>
    /// What ASP.NET runs as the last step of a shutdown, on a thread of its own, in place of unloading the AppDomain:
    /// ends the application, once its requests have finished, and calls the handlers of <see cref="AppDomain.DomainUnload"/>
    /// it has added, as an unload would. Not the host's, which is still running. Throws nothing.
    /// </summary>
    static void Unload(object runtime)
    {
        try
        {
            // waits for the requests, drops the cache, and raises Application_End
            Invoke(typeof(HttpRuntime).GetMethod("Dispose", Instance) ?? throw Missing("HttpRuntime.Dispose"), runtime);
        }
        catch (Exception e)
        {
            HostCallbacks.TryLog(HostCallbacks.Error, "Ending the integrated ASP.NET application failed: ", e);
        }

        try
        {
            foreach (var handler in DomainUnloadHandlers().Except(hostHandlers).Cast<EventHandler>())
            {
                try
                {
                    handler(AppDomain.CurrentDomain, EventArgs.Empty);
                }
                catch (Exception e)
                {
                    HostCallbacks.TryLog(HostCallbacks.Error, "A DomainUnload handler of the integrated ASP.NET application failed: ", e);
                }
            }
        }
        catch (Exception e)
        {
            HostCallbacks.TryLog(HostCallbacks.Error, "Calling the DomainUnload handlers of the integrated ASP.NET application failed: ", e);
        }

        HostCallbacks.HostUnloaded(token);
    }

    static Delegate[] DomainUnloadHandlers()
    {
        var field = typeof(AppDomain).GetField("_domainUnload", Instance) ?? throw Missing("AppDomain._domainUnload");
        return (field.GetValue(AppDomain.CurrentDomain) as Delegate)?.GetInvocationList() ?? Array.Empty<Delegate>();
    }

    /// <summary>
    /// Calls a method by reflection, throwing what it throws.
    /// </summary>
    internal static void Invoke(MethodInfo method, object target, params object?[] arguments)
    {
        try
        {
            method.Invoke(target, arguments);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
        }
    }

    internal static Exception Missing(string member) => new MissingMemberException($"This .NET Framework has no {member}, which an integrated application needs.");

}
