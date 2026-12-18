using System;
using System.Diagnostics;
using System.Threading;

using Alethic.AspNetCore.SystemWeb.Interop;

using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// An application in external AppDomains, which ASP.NET creates for it, as under IIS. After ASP.NET unloads one, on a
/// <c>web.config</c> edit say, or because the application asked, it creates another for the next request, under the same
/// app ID.
/// </summary>
class ExternalApplication : SystemWebApplication
{

    /// <summary>
    /// How many new AppDomains in a row may begin to unload as they are created, each let go and the next created at
    /// once, before the request that wanted one gets 503, and the application's requests get 503 for
    /// <see cref="SystemWebApplication.RetryDelay"/>. One is a change made while it was created, a deployment's say;
    /// start-up code that changes what ASP.NET watches, or unloads the AppDomain itself, has every one go, and each costs
    /// an AppDomain.
    /// </summary>
    protected const int MaxAbandoned = 3;

    /// <summary>
    /// How long the application waits for its last AppDomain, still registered under the app ID they share, to leave
    /// ASP.NET's table, from the first attempt that found it there, before requests get 503 until it has left. The host
    /// asks for a new AppDomain once ASP.NET has stopped the last, or has asked whether that is to serve on, either of which
    /// it does only after taking it out, so this is rare: one a host before this one left, say, which ASP.NET keeps there
    /// while it waits out file changes, as long as httpRuntime's <c>waitChangeNotification</c> and
    /// <c>maxWaitChangeNotification</c> say.
    /// </summary>
    protected static readonly TimeSpan PreviousTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How often, meanwhile, it looks again.
    /// </summary>
    protected static readonly TimeSpan PreviousPoll = TimeSpan.FromMilliseconds(20);

    readonly HostingMode mode;

    // since the first attempt found the last AppDomain still registered, while every attempt since has; used by one
    // creation at a time
    Stopwatch? previousSince;

    public ExternalApplication(string virtualPath, SystemWebApplicationOptions options, ILogger logger) :
        base(virtualPath, options, logger)
    {
        mode = options.Recycling switch
        {
            SystemWebRecycling.OnChange => HostingMode.External,
            SystemWebRecycling.Overlapped => HostingMode.ExternalOverlapped,
            SystemWebRecycling.Never => HostingMode.ExternalUnwatched,
            _ => throw new ArgumentOutOfRangeException(nameof(options), options.Recycling, "Not a way for an application to recycle."),
        };
    }

#if !NET

    protected override void ClaimProcess() => AppDomainUse.Claim(false);

#endif

    /// <summary>
    /// Creates an AppDomain, or returns <c>null</c> if there is none to call yet; nothing has failed then. While the last
    /// one is still registered under the app ID, waits for it to leave ASP.NET's table, up to
    /// <see cref="PreviousTimeout"/> from the first attempt that found it there, whichever request made it: so the
    /// requests queued behind the one that waited get 503 at once, rather than each waiting as long again, until it has
    /// left. The application never moves to another app ID, which would cost it its compiled output. A new AppDomain that
    /// begins to unload as it is created is let go, and another created at once, up to <see cref="MaxAbandoned"/> in a
    /// row. Once the application has stopped, no other attempt follows the one under way, which is all Stop waits for.
    /// </summary>
    protected override HostSlot? CreateHost()
    {
        var waited = false;
        var abandoned = 0;
        while (true)
        {
            var slot = TryCreateHost(out var letGo);
            if (slot != null || letGo)
            {
                // the last AppDomain, if there was one, had left the table
                previousSince = null;
                if (slot != null)
                    return slot;
            }

            // none to call yet; and once the application has stopped, no other attempt, which could only create an
            // AppDomain for Stop to wait out and unload
            if (IsStopped)
                return null;

            if (letGo)
            {
                if (++abandoned < MaxAbandoned)
                    continue;

                // not an error ASP.NET reported, but the next attempt would most likely cost another AppDomain for nothing
                BackOff(RetryDelay);

                Logger.LogWarning("The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} began to unload as it was created {Count} times in a row, so requests get 503 for the next {Seconds} s. Does the application's start-up change its bin, App_Code, App_Browsers or web.config, or unload its AppDomain?", VirtualPath, PhysicalPath, abandoned, RetryDelay.TotalSeconds);
                return null;
            }

            if (previousSince == null)
            {
                previousSince = Stopwatch.StartNew();
                Logger.LogInformation("The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still registered under app ID {AppId}; waiting up to {Seconds} s for it to go.", VirtualPath, PhysicalPath, AppId, PreviousTimeout.TotalSeconds);
            }

            if (previousSince.Elapsed >= PreviousTimeout)
            {
                // said once, by the request that waited
                if (waited)
                    Logger.LogWarning("The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} was still registered under app ID {AppId} after {Seconds} s, so no new one was created; requests get 503 until it goes.", VirtualPath, PhysicalPath, AppId, PreviousTimeout.TotalSeconds);

                return null;
            }

            waited = true;
            Thread.Sleep(PreviousPoll);
        }
    }

    /// <summary>
    /// Creates an AppDomain, if it can: see <see cref="HostBridge.CreateHost"/>. That may have to wait for other
    /// applications' first; <paramref name="creating"/> is called, on this thread, as ASP.NET begins.
    /// </summary>
    protected HostSlot? TryCreateHost(out bool letGo, Action? creating = null) => HostBridge.CreateHost(mode, PhysicalPath, VirtualPath, AppId, creating, OnLeaving, out letGo);

    /// <summary>
    /// ASP.NET has decided to unload an AppDomain of an application hosted with <see cref="HostingMode.ExternalOverlapped"/>,
    /// and asks, on a thread of its own, whether that is to serve on, until <see cref="HostBridge.StopHost"/>. One that has
    /// nothing to serve unloads whatever this returns: <paramref name="canServe"/> is <c>false</c>.
    /// </summary>
    protected virtual bool OnLeaving(HostSlot slot, bool canServe) => false;

    protected override void OnCreateFailed(Exception exception, bool starting)
    {
        if (starting)
            Logger.LogError(exception, "Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed.", VirtualPath, PhysicalPath);
        else
            Logger.LogError(exception, "Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed; requests get 503 for the next {Seconds} s.", VirtualPath, PhysicalPath, RetryDelay.TotalSeconds);
    }

    protected override void OnCreated(HostSlot slot, bool starting, TimeSpan elapsed)
    {
        Logger.LogInformation("ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} created in {Elapsed} ms.", VirtualPath, PhysicalPath, (int)elapsed.TotalMilliseconds);

        // at start, Start unloads it and fails instead
        if (slot.HostingInitFailed && !starting)
            Logger.LogWarning("ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it unloads the AppDomain, which it does after the first; then requests get 503 until {Seconds} s after this attempt, rather than each creating another AppDomain.", VirtualPath, PhysicalPath, RetryDelay.TotalSeconds);
        else if (slot.InitializationFailed && !starting)
            Logger.LogWarning("ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it unloads the AppDomain.", VirtualPath, PhysicalPath);
    }

}
