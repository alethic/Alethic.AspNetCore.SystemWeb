using System;
using System.Collections.Generic;
using System.Configuration;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Policy;
using System.Threading;
using System.Web;
using System.Web.Configuration;
using System.Web.Hosting;

using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// Hosts an application in the AppDomain of its .NET Framework host, the default one, rather than in one that ASP.NET
/// creates for it: the process then has no other, and never recycles. ASP.NET has no public way to do that.
/// <c>ApplicationManager</c> makes an AppDomain, gives it the data System.Web reads its own identity from, and initializes
/// a <see cref="HostingEnvironment"/> in it; this does the rest to the AppDomain that is there, through System.Web's and
/// the runtime's own internals (<see cref="Internals"/>).
/// </summary>
/// <remarks>
/// The default AppDomain can't unload, and ASP.NET, which ends every shutdown by unloading its AppDomain, tries again
/// for ever if that fails. So that last step is replaced by <see cref="End"/>, which ends the application as an unload
/// would and leaves the AppDomain. And file changes are not watched, so no change starts a shutdown.
/// </remarks>
sealed class IntegratedHosting : ApplicationHosting
{

    static int started;

    // what web.config says of the AppDomain an application is to have
    SiteConfiguration? configuration;

    // the AppDomain's DomainUnload handlers from before the application, which are the host's
    Delegate[] hostHandlers = Array.Empty<Delegate>();

    protected override IEnumerable<HostingStep> Steps =>
    [
        ClaimAppDomain,
        IdentifyApplication,
        ApplyConfiguration,
        KeepMinimumOfThreads,
        InitializeHosting,
        IgnoreFileChanges,
        Attach,
    ];

    /// <summary>
    /// Takes the AppDomain, which runs one application in its life: what that leaves in System.Web's statics can't be taken
    /// back.
    /// </summary>
    int ClaimAppDomain(HostingContext context, Func<int> next)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("A process runs one integrated application, once, and it already has.");
        if (AppDomain.CurrentDomain.GetData(".appDomain") != null)
            throw new InvalidOperationException($"This AppDomain already hosts the ASP.NET application {AppDomain.CurrentDomain.GetData(".appId")}.");

        hostHandlers = DomainUnloadHandlers();
        return next();
    }

    /// <summary>
    /// Gives the AppDomain what System.Web, in any AppDomain, reads to learn that it hosts an application, and which.
    /// </summary>
    int IdentifyApplication(HostingContext context, Func<int> next)
    {
        var domain = AppDomain.CurrentDomain;
        domain.SetData(".appDomain", "*");
        domain.SetData(".appId", context.AppId);
        domain.SetData(".appPath", context.PhysicalPath);
        domain.SetData(".appVPath", context.VirtualPath);
        domain.SetData(".domainId", context.AppId + "-1-" + DateTime.UtcNow.ToFileTime().ToString(CultureInfo.InvariantCulture));

        // Which ASP.NET names the folder for its compiled output by: by the host's executable, two applications served by the
        // same one would share it. It is the name ApplicationManager gives an application's AppDomain, so this application
        // finds what it compiled in an AppDomain of its own too
        var hash = Internals.Method(Internals.Type("System.Web.Util.StringUtil"), "GetStringHashCode", typeof(string));
        var name = (int)Internals.Invoke(hash, null, context.AppId.ToLowerInvariant() + context.PhysicalPath.ToLowerInvariant())!;
        domain.SetData("APP_NAME", name.ToString("x", CultureInfo.InvariantCulture));

        return next();
    }

    /// <summary>
    /// Applies what <c>ApplicationManager</c> reads from <c>web.config</c> for the AppDomain it makes, and has
    /// <see cref="ConfigurationManager"/> ready to read the rest.
    /// </summary>
    int ApplyConfiguration(HostingContext context, Func<int> next)
    {
        configuration = new SiteConfiguration(context.PhysicalPath);

        var domain = AppDomain.CurrentDomain;
        if (configuration.TargetFramework != null)
            domain.SetData("ASPNET_TARGETFRAMEWORK", configuration.TargetFramework);
        if (configuration.DefaultRegexMatchTimeout != null)
            domain.SetData("REGEX_DEFAULT_MATCH_TIMEOUT", configuration.DefaultRegexMatchTimeout.Value);
        foreach (var setting in configuration.Switches)
            AppContext.SetSwitch(setting.Key, setting.Value);

        ForgetConfiguration(context.Token);
        if (configuration.UseTaskFriendlySynchronizationContext)
            SetAppDomainManager(context.Token);

        return next();
    }

    /// <summary>
    /// Has <see cref="ConfigurationManager"/> start over, if the host has used it: it reads one configuration in an
    /// AppDomain, and refuses ASP.NET's once it has read another.
    /// </summary>
    static void ForgetConfiguration(long token)
    {
        var state = Internals.Field(typeof(ConfigurationManager), "s_initState");
        var notStarted = Enum.ToObject(state.FieldType, 0);
        if (state.GetValue(null).Equals(notStarted))
            return;

        Internals.Field(typeof(ConfigurationManager), "s_configSystem").SetValue(null, null);
        Internals.Field(typeof(ConfigurationManager), "s_initError").SetValue(null, null);
        state.SetValue(null, notStarted);
        HostCallbacks.Log(HostCallbacks.Debug, LogEvents.ConfigurationRead, token, "The host had read its .NET Framework configuration file; ConfigurationManager reads the application's web.config from now on.");
    }

    /// <summary>
    /// Gives the AppDomain the manager ASP.NET gives its own from .NET Framework 4.5 on, which keeps a request's
    /// principal and culture over an <c>await</c>. A host that has one of its own keeps it.
    /// </summary>
    static void SetAppDomainManager(long token)
    {
        if (AppDomain.CurrentDomain.DomainManager != null)
        {
            HostCallbacks.Log(HostCallbacks.Warning, LogEvents.OtherAppDomainManager, token, $"The process has an AppDomainManager, {AppDomain.CurrentDomain.DomainManager.GetType()}, so ASP.NET's isn't used: what a request sets Thread.CurrentPrincipal to may not last over an await.");
            return;
        }

        var type = Internals.Method(Internals.Type("System.Web.Hosting.ApplicationManager+AspNetAppDomainManager"), "GetAspNetAppDomainManagerType", typeof(bool), typeof(bool));
        var manager = Activator.CreateInstance((Type)Internals.Invoke(type, null, true, false)!, true);
        Internals.Field(typeof(AppDomain), "_domainManager").SetValue(AppDomain.CurrentDomain, manager);
    }

    /// <summary>
    /// Initializes ASP.NET for the application, and makes its <see cref="NativeHost"/>. What fails for the application's own
    /// reasons doesn't throw: ASP.NET keeps the error, as in an AppDomain it creates, for
    /// <see cref="HostingEnvironment.InitializationException"/> and for the application's requests.
    /// </summary>
    int InitializeHosting(HostingContext context, Func<int> next)
    {
        // not watched from the start, as a change while ASP.NET comes up would end the application, which can't start again
        var parametersType = Internals.Type("System.Web.Hosting.HostingEnvironmentParameters");
        var parameters = Activator.CreateInstance(parametersType, true);
        Internals.Property(parametersType, "FcnMode").SetValue(parameters, FcnMode.Disabled);

        // before HttpRuntime starts, which makes its file watcher then, by these
        var environment = new HostingEnvironment();
        Internals.Field(typeof(HostingEnvironment), "_hostingParameters").SetValue(environment, parameters);
        RuntimeHelpers.RunClassConstructor(typeof(HttpRuntime).TypeHandle);
        if (HttpRuntime.AppDomainAppId != context.AppId)
            throw new InvalidOperationException("System.Web was used in the host before the application was mapped, and has started without it. Map the application before the host uses anything in System.Web.");

        // before anything of the application's runs, which may shut it down
        var runtime = Internals.Field(typeof(HttpRuntime), "_theRuntime").GetValue(null);
        var token = context.Token;
        var application = $"{context.VirtualPath} at {context.PhysicalPath} (host {token})";
        Internals.Field(typeof(HttpRuntime), "_appDomainUnloadallback").SetValue(runtime, new WaitCallback(_ => End(runtime, token, application)));

        HostAssemblies.Reference(token);

        var path = Internals.Invoke(Internals.Method(Internals.Type("System.Web.VirtualPath"), "Create", typeof(string)), null, context.VirtualPath);
        var host = (IApplicationHost)Activator.CreateInstance(Internals.Type("System.Web.Hosting.SimpleApplicationHost"), BindingFlags.NonPublic | BindingFlags.Instance, null, [path, context.PhysicalPath], null);
        var initialize = Internals.Method(typeof(HostingEnvironment), "Initialize", typeof(ApplicationManager), typeof(IApplicationHost), typeof(IConfigMapPathFactory), parametersType, typeof(PolicyLevel), typeof(Exception));
        Internals.Invoke(initialize, environment, ApplicationManager.GetApplicationManager(), host, host.GetConfigMapPathFactory(), parameters, null, configuration!.Error);

        context.Host = new NativeHost();
        return next();
    }

    /// <summary>
    /// Attaches the <see cref="NativeHost"/> to the host, in an AppDomain that stays when the application ends.
    /// </summary>
    int Attach(HostingContext context, Func<int> next) => context.Host!.Attach((long)context.Bridge, (long)context.HostTable, false);

    /// <summary>
    /// What ASP.NET runs as the last step of a shutdown, on a thread of its own, in place of unloading the AppDomain:
    /// ends the application, once its requests have finished, calls the handlers of <see cref="AppDomain.DomainUnload"/>
    /// it has added, as an unload would, and tells the host. Not the host's own handlers, as the host is still running.
    /// Throws nothing.
    /// </summary>
    /// <param name="runtime">ASP.NET's runtime of the application.</param>
    /// <param name="token">The host's token of the application.</param>
    /// <param name="application">What the application is, as the log names it.</param>
    void End(object runtime, long token, string application)
    {
        try
        {
            // waits for the requests, drops the cache, and raises Application_End
            Internals.Invoke(Internals.Method(typeof(HttpRuntime), "Dispose"), runtime);
        }
        catch (Exception e)
        {
            TryLogError(LogEvents.IntegratedEndFailed, "Ending the integrated ASP.NET application for {0} failed.", token, application, e);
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
                    TryLogError(LogEvents.DomainUnloadHandlerFailed, "A DomainUnload handler of the integrated ASP.NET application for {0} failed.", token, application, e);
                }
            }
        }
        catch (Exception e)
        {
            TryLogError(LogEvents.DomainUnloadHandlersFailed, "Calling the DomainUnload handlers of the integrated ASP.NET application for {0} failed.", token, application, e);
        }

        HostCallbacks.HostUnloaded(token);
    }

    /// <summary>
    /// Logs <paramref name="format"/> as an Error, with <paramref name="application"/> for its <c>{0}</c>, and
    /// <paramref name="exception"/> as its exception, throwing nothing: the message is built inside the guard.
    /// </summary>
    static void TryLogError(int eventId, string format, long token, string application, Exception exception)
    {
        try
        {
            HostCallbacks.Log(HostCallbacks.Error, eventId, token, string.Format(CultureInfo.InvariantCulture, format, application), exception);
        }
        catch
        {

        }
    }

    static Delegate[] DomainUnloadHandlers() =>
        (Internals.Field(typeof(AppDomain), "_domainUnload").GetValue(AppDomain.CurrentDomain) as Delegate)?.GetInvocationList() ?? Array.Empty<Delegate>();

}
