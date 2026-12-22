using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Logging;

using Microsoft.Extensions.Logging;

#if NET
using ApplicationLifetime = Microsoft.Extensions.Hosting.IHostApplicationLifetime;
#else
using ApplicationLifetime = Microsoft.AspNetCore.Hosting.IApplicationLifetime;
#endif

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// The classic ASP.NET applications of one host. Registered by <c>AddSystemWeb</c>; stops its applications once the
/// host has stopped taking requests.
/// </summary>
sealed class SystemWebRuntime
{

    readonly SystemWebLogs logs;
    readonly ApplicationLifetime lifetime;
    readonly List<SystemWebApplication> applications = new List<SystemWebApplication>();

    public SystemWebRuntime(ILoggerFactory loggerFactory, ApplicationLifetime lifetime)
    {
        this.lifetime = lifetime;
        logs = new SystemWebLogs(loggerFactory);

        // after the server has stopped, so no new request arrives while ASP.NET unloads
        lifetime.ApplicationStopped.Register(Stop);
    }

    /// <summary>
    /// Cancelled once the host begins to stop.
    /// </summary>
    public CancellationToken Stopping => lifetime.ApplicationStopping;

    /// <summary>
    /// Adds an application, starting the .NET Framework side if this is the first in the process: one for each
    /// <c>MapSystemWeb</c>, and for a registered application, the one its keyed service makes. On an operating system other
    /// than Windows, throws before it looks at the application.
    /// </summary>
    public SystemWebApplication AddApplication(SystemWebRegistration registration)
    {
#if NET
        // before anything of the application's: on another operating system its folder, for one, would seem not to be there
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("System.Web runs only on Windows.");
#endif

        // before the .NET Framework side starts, as this checks the folder: once started, it stays for the life of the process
        var application = Create(registration.VirtualPath, registration.CreateOptions());
        application.Name = registration.Name;

        HostBridge.EnsureStarted(logs);
        application.Start();

        lock (applications)
            applications.Add(application);

        return application;
    }

    SystemWebApplication Create(string virtualPath, SystemWebApplicationOptions options) => options.Recycling == SystemWebRecycling.Overlapped ? new OverlappedApplication(virtualPath, options, logs) : new ExternalApplication(virtualPath, options, logs);

    void Stop()
    {
        SystemWebApplication[] stopping;
        lock (applications)
            stopping = applications.ToArray();

        try
        {
            Task.WaitAll(stopping.Select(a => Task.Run(a.Stop)).ToArray());
        }
        finally
        {
            // the host's loggers go with it: what the bridge logs for no host in particular goes to another, if one runs
            HostBridge.Forget(logs);
        }
    }

}
