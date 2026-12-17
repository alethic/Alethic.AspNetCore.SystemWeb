#if !NET

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// An application integrated into the host: it runs in the host's own AppDomain, which it starts in once. No other can
/// follow it in the process, so if it ends before the host, it stops the host.
/// </summary>
sealed class IntegratedApplication : SystemWebApplication
{

    readonly Action stopHost;

    // whether the one start has been made, whatever came of it; used by one creation at a time
    bool started;

    public IntegratedApplication(string virtualPath, SystemWebApplicationOptions options, ILogger logger, Action stopHost) :
        base(virtualPath, options, logger)
    {
        this.stopHost = stopHost;
        RefuseToServeHost();
    }

    /// <summary>
    /// Throws if the application's folder has the host's in it, where ASP.NET would serve the host's assemblies and
    /// settings as files. A host that has the application's code and its pages in one project, and copies the pages beside
    /// its executable, would. Below a hidden segment, as a project's <c>bin</c> is, it isn't served.
    /// </summary>
    void RefuseToServeHost()
    {
        var host = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd('\\') + '\\';
        if (!host.StartsWith(PhysicalPath, StringComparison.OrdinalIgnoreCase))
            return;

        var below = host.Substring(PhysicalPath.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (!below.Any(s => Options.HiddenSegments.Contains(s, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException($"The application's folder {PhysicalPath} has the host's own folder {host} in it, whose assemblies and settings would be served. Give the application a folder of its own, such as Path.Combine(AppContext.BaseDirectory, \"site\").");
    }

    protected override void ClaimProcess() => AppDomainUse.Claim(true);

    /// <summary>
    /// Starts the application in the host's AppDomain, the first time. After that it has ended, or never started, and
    /// returns <c>null</c>: the host is stopping.
    /// </summary>
    protected override HostSlot? CreateHost()
    {
        if (started)
            return null;

        started = true;
        return HostBridge.CreateHost(HostingMode.Integrated, PhysicalPath, VirtualPath, AppId, null, null, out _);
    }

    protected override void OnCreateFailed(Exception exception, bool starting)
    {
        Logger.LogError(exception, "Starting the ASP.NET application for {VirtualPath} at {PhysicalPath} in the host's AppDomain failed.", VirtualPath, PhysicalPath);

        // at start, the failure fails MapIntegratedSystemWeb
        if (!starting)
            StopHost();
    }

    protected override void OnCreated(HostSlot slot, bool starting, TimeSpan elapsed)
    {
        Logger.LogInformation("ASP.NET application for {VirtualPath} at {PhysicalPath} started in the host's AppDomain in {Elapsed} ms.", VirtualPath, PhysicalPath, (int)elapsed.TotalMilliseconds);

        // at start, Start ends it and fails instead, or goes on to OnStarted
        if (starting)
            return;

        if (slot.InitializationFailed)
            Logger.LogWarning("ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it ends the application, which stops the host.", VirtualPath, PhysicalPath);

        StopHostWith(slot);
    }

    protected override void OnStarted(HostSlot slot)
    {
        // nothing can start it again
        if (slot.IsRetired)
            throw new InvalidOperationException($"The ASP.NET application for {VirtualPath} at {PhysicalPath} ended as it started. Does its start-up unload its AppDomain?");

        StopHostWith(slot);
    }

    /// <summary>
    /// Stops the host once the application begins to end, unless the host is what ends it. No other can start in the
    /// process, which would answer 503 from then on.
    /// </summary>
    void StopHostWith(HostSlot slot) => slot.Retired.ContinueWith(_ =>
    {
        if (IsStopped)
            return;

        Logger.LogCritical("The ASP.NET application for {VirtualPath} at {PhysicalPath} is ending, and can't start again in this process, so the host is stopping. The log has ASP.NET's reason.", VirtualPath, PhysicalPath);
        StopHost();
    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    void StopHost()
    {
        try
        {
            stopHost();
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Stopping the host failed.");
        }
    }

}

#endif
