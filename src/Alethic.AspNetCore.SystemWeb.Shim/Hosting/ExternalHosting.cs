using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.Remoting;
using System.Security;
using System.Security.Policy;
using System.Web.Hosting;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// Hosts an application in an AppDomain ASP.NET creates for it, under the application's app ID, as IIS does. ASP.NET
/// unloads it by its own rules: after a change to the application's files, if the step this is given leaves it to ASP.NET
/// what one does, or when the application asks.
/// </summary>
/// <remarks>
/// ASP.NET creates an AppDomain only around an object of a type the AppDomain finds by name, in the GAC or in the site's
/// bin, which this assembly is in neither: so it creates it around an <see cref="ISAPIRuntime"/>, as IIS does, and the
/// <see cref="NativeHost"/> is then created in it from the file this assembly was loaded from.
/// </remarks>
sealed class ExternalHosting : ApplicationHosting
{

    static readonly object createLock = new object();

    readonly ApplicationManager manager = ApplicationManager.GetApplicationManager();
    readonly HostingStep onceUp;

    // the one ASP.NET created for this start, and whether the NativeHost in it may have used the host table
    AppDomain? domain;
    bool attaching;

    /// <param name="onceUp">
    /// What sets this way of hosting apart: a step that runs once the AppDomain is up, with the <see cref="NativeHost"/> in
    /// it, and before the host may call it.
    /// </param>
    public ExternalHosting(HostingStep onceUp)
    {
        this.onceUp = onceUp;
    }

    protected override IEnumerable<HostingStep> Steps
    {
        get
        {
            // first without the lock, which other applications' creations hold, as the host asks again every few
            // milliseconds while an AppDomain stays registered; then again, and CreateObject, under it: no AppDomain is
            // then registered under the ID but the one CreateObject creates, and only this application creates under it
            yield return RequireFreeAppId;
            yield return OneAtATime;
            yield return RequireFreeAppId;

            yield return KeepLimitsOfThreads;
            yield return CreateAppDomain;
            yield return EnterAppDomain;
            yield return PublishValues;

            // up to here a change has ASP.NET start over with another AppDomain, as one that came up half on the old
            // files and half on the new would otherwise stay that way
            yield return onceUp;

            yield return Attach;
        }
    }

    /// <summary>
    /// Goes on only if no AppDomain is registered under the app ID.
    /// </summary>
    int RequireFreeAppId(HostingContext context, Func<int> next)
    {
        if (Registered(context.AppId) == null)
            return next();

        // The host asks for an AppDomain only once its last, if it had one, has left the table: ASP.NET has stopped that, or
        // it serves until this one takes over. So this is another: one a host before this one left, say, which ASP.NET keeps
        // in the table while it waits out file changes (httpRuntime's waitChangeNotification); or one let go as it was
        // created, as its shutdown began on the thread creating it, which stays in the table until it unloads. Created now,
        // the new object would land in it, as with its ISAPIRuntime gone nothing tells CreateObject it is there. So it is
        // told to go, should ASP.NET not have decided to unload it at all, and the host tries again in a moment
        try
        {
            manager.ShutdownApplication(context.AppId);
        }
        catch (AppDomainUnloadedException)
        {
            // gone since
        }

        return NativeBridgeTable.StillRegistered;
    }

    /// <summary>
    /// Has the rest wait for other applications' creations. CreateObject is not safe to call concurrently: it writes the
    /// default AppDomain's data store, a plain Dictionary, and two at once corrupt it for every later call in the process.
    /// </summary>
    int OneAtATime(HostingContext context, Func<int> next)
    {
        lock (createLock)
            return next();
    }

    /// <summary>
    /// Has ASP.NET create the AppDomain. One that ASP.NET begins to unload as it is created, a change to bin say, is let go,
    /// and the host may try again with a new one, also when it has unloaded before <c>CreateObject</c> could return; what
    /// the rest fails in starts to unload before the exception goes on.
    /// </summary>
    int CreateAppDomain(HostingContext context, Func<int> next)
    {
        ISAPIRuntime? runtime = null;
        int result;
        HostCallbacks.HostCreating(context.Token);
        try
        {
            // Not throwOnError: with it, an application that fails to initialize throws before ApplicationManager records its
            // AppDomain, which then nothing can unload; without it, ASP.NET keeps the error for the AppDomain's requests, as
            // under IIS
            runtime = (ISAPIRuntime)manager.CreateObject(context.AppId, typeof(ISAPIRuntime), context.VirtualPath, context.PhysicalPath, true, false);

            // out of the table already if ASP.NET began to unload it while it was created: let go before this assembly is
            // even loaded into it
            domain = Registered(context.AppId);
            result = domain != null ? next() : NativeBridgeTable.Abandoned;
        }
        catch (AppDomainUnloadedException) when (!attaching)
        {
            // unloaded since, which it began to as it was created; or before CreateObject could return, which then throws
            // this: start-up code that went on after HttpRuntime.UnloadAppDomain(), say, until ASP.NET's unload aborted it.
            // Then there is no ISAPIRuntime to release, and ApplicationManager's table has the AppDomain only as one
            // unloaded, if at all, which CreateObject replaces
            result = NativeBridgeTable.Abandoned;
        }
        catch
        {
            // what the attempt registered goes too: an AppDomain the NativeHost could not be created in, or one whose Attach
            // failed
            context.Host = null;
            if (runtime != null)
                Release(runtime, context);

            Unload(context);
            throw;
        }

        // only now that the NativeHost is registered: the AppDomain keeps a registered object, where the ISAPIRuntime gone
        // first would have left it none, and ASP.NET unloads an AppDomain once its last one goes. Which is what is wanted of
        // one let go: it goes, and the next attempt waits for it to, should it still be in ApplicationManager's table
        if (runtime != null)
            Release(runtime, context);

        if (result == NativeBridgeTable.Abandoned)
        {
            context.Host = null;
            try
            {
                HostCallbacks.Log(HostCallbacks.Information, LogEvents.LetGo, context.Token, $"The ASP.NET AppDomain for {context.VirtualPath} at {context.PhysicalPath} began to unload while it was created, and was let go.");
            }
            catch
            {
                // let go all the same: not a failed attempt
            }
        }
        else if (result == NativeBridgeTable.PartialTrust)
        {
            // with nothing of the library's in it, it goes as one that failed does, and whatever else it registered too
            Unload(context);
        }

        return result;
    }

    /// <summary>
    /// Creates the <see cref="NativeHost"/> in the AppDomain, which loads this assembly there, unless the AppDomain refuses
    /// it, as one in partial trust does.
    /// </summary>
    int EnterAppDomain(HostingContext context, Func<int> next)
    {
        try
        {
            context.Host = (NativeHost)domain!.CreateInstanceFromAndUnwrap(typeof(NativeHost).Assembly.Location, typeof(NativeHost).FullName);
        }
        catch (Exception e) when (e is SecurityException || e.InnerException is PolicyException)
        {
            // What a trust level short of Full does to code from outside the application's folder and the GAC: loading it
            // from its file demands a permission the AppDomain's grant set lacks; or, in the legacy CAS model, where the
            // AppDomain itself is fully trusted, its policy gives the assembly no permission to run, which the load reports
            // as a FileLoadException
            TryLog(HostCallbacks.Error, LogEvents.PartialTrust, "The ASP.NET AppDomain {0} is in partial trust, which isn't supported: it refuses the library.", context, e);
            return NativeBridgeTable.PartialTrust;
        }

        return next();
    }

    /// <summary>
    /// Attaches the <see cref="NativeHost"/> to the host, unless the AppDomain has begun to go.
    /// </summary>
    int Attach(HostingContext context, Func<int> next)
    {
        // Still in the table, but going all the same if its shutdown began on this thread, inside CreateObject: start-up code
        // that HostingEnvironment.Initialize ran, a PreApplicationStartMethod or AppInitialize that called
        // HttpRuntime.UnloadAppDomain() say. ASP.NET then took it out of the table before CreateObject put it there, where it
        // stays until it unloads. The AppDomain itself knows
        if (context.Host!.HasLeftTable())
            return NativeBridgeTable.Abandoned;

        attaching = true;
        var result = context.Host.Attach((long)context.Bridge, (long)context.HostTable);

        // Attach stops the NativeHost at once if the AppDomain has begun to leave the table since, as ASP.NET's pass over the
        // registered objects may have come before the NativeHost was among them. Should it not have been able to tell, the
        // table tells too: out of it by now, the NativeHost stops here
        if (Registered(context.AppId) == null)
        {
            try
            {
                context.Host.StopNow();
            }
            catch (AppDomainUnloadedException)
            {
                // gone already, which the host has heard
            }
        }

        return result;
    }

    /// <summary>
    /// The AppDomain registered under an app ID, or <c>null</c>: also for one that has unloaded without leaving the
    /// table, which <c>CreateObject</c> replaces.
    /// </summary>
    AppDomain? Registered(string id)
    {
        try
        {
            return manager.GetAppDomain(id);
        }
        catch (AppDomainUnloadedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Unregisters the <see cref="ISAPIRuntime"/> ASP.NET created an AppDomain around, which has done its part. Its
    /// <see cref="IRegisteredObject.Stop"/> calls <c>AppDomainRestart</c> in <c>webengine4.dll</c>, which is meant for
    /// IIS, so it goes before ASP.NET would stop it. Unregistering an AppDomain's last registered object starts its
    /// unloading. Throws nothing.
    /// </summary>
    static void Release(ISAPIRuntime runtime, HostingContext context)
    {
        try
        {
            runtime.StopProcessing();
        }
        catch (Exception e) when (IsGone(e))
        {
            // which it began to as it was created
        }
        catch (Exception e)
        {
            // ASP.NET stops a registered ISAPIRuntime with the other objects
            TryLog(HostCallbacks.Warning, LogEvents.UnregisterFailed, "Unregistering the ISAPIRuntime of the ASP.NET AppDomain {0} failed.", context, e);
        }
    }

    /// <summary>
    /// Starts unloading what a failed attempt created under an app ID: nothing else is registered under it. Throws
    /// nothing.
    /// </summary>
    void Unload(HostingContext context)
    {
        try
        {
            manager.ShutdownApplication(context.AppId);
        }
        catch (Exception e) when (IsGone(e))
        {
            // gone since, though an AppDomain that unloaded may stay in ApplicationManager's table: see Registered
        }
        catch (Exception e)
        {
            TryLog(HostCallbacks.Error, LogEvents.UnloadAfterFailureFailed, "The ASP.NET AppDomain {0} failed to start, and starting to unload it failed too.", context, e);
        }
    }

    /// <summary>
    /// Whether a call failed as its AppDomain has unloaded, which is nothing to report.
    /// </summary>
    static bool IsGone(Exception e) => e is AppDomainUnloadedException or RemotingException;

    /// <summary>
    /// Logs <paramref name="format"/>, with what the AppDomain is for in its <c>{0}</c>, and <paramref name="exception"/> as
    /// its exception, throwing nothing: the message is built inside the guard.
    /// </summary>
    static void TryLog(int level, int eventId, string format, HostingContext context, Exception exception)
    {
        try
        {
            HostCallbacks.Log(level, eventId, context.Token, string.Format(CultureInfo.InvariantCulture, format, $"for {context.VirtualPath} at {context.PhysicalPath} (host {context.Token})"), exception);
        }
        catch
        {

        }
    }

}
