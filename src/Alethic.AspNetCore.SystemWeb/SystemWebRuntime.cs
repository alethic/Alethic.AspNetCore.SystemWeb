using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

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

    readonly ILoggerFactory loggerFactory;
    readonly ILogger logger;
    readonly ApplicationLifetime lifetime;
    readonly IEnumerable<SystemWebRegistration> registrations;
    readonly List<SystemWebApplication> applications = new List<SystemWebApplication>();

    public SystemWebRuntime(ILoggerFactory loggerFactory, ApplicationLifetime lifetime, IEnumerable<SystemWebRegistration> registrations)
    {
        this.loggerFactory = loggerFactory;
        this.lifetime = lifetime;
        this.registrations = registrations;
        logger = loggerFactory.CreateLogger("Alethic.AspNetCore.SystemWeb");

        // after the server has stopped, so no new request arrives while ASP.NET unloads
        lifetime.ApplicationStopped.Register(Stop);
    }

    /// <summary>
    /// Cancelled once the host begins to stop.
    /// </summary>
    public CancellationToken Stopping => lifetime.ApplicationStopping;

    /// <summary>
    /// The application registered as <paramref name="name"/>: added for its first mapping, and the same one for every other.
    /// </summary>
    public SystemWebApplication GetApplication(string name)
    {
        var registration = registrations.FirstOrDefault(r => r.Name == name)
            ?? throw new InvalidOperationException($"No classic ASP.NET application is registered as \"{name}\". Call services.AddSystemWebApplication before mapping it.");

        lock (applications)
            if (applications.Find(a => a.Name == registration.Name) is { } application)
                return application;

        return AddApplication(registration);
    }

    /// <summary>
    /// Adds an application, starting the .NET Framework side if this is the first in the process.
    /// </summary>
    public SystemWebApplication AddApplication(SystemWebRegistration registration)
    {
        // first, as it checks the folder: the .NET Framework side, once started, stays for the life of the process
        var application = Create(registration.VirtualPath, registration.CreateOptions(), registration.Integrated);
        application.Name = registration.Name;

        HostBridge.EnsureStarted(loggerFactory);
        application.Start();

        lock (applications)
            applications.Add(application);

        return application;
    }

    SystemWebApplication Create(string virtualPath, SystemWebApplicationOptions options, bool integrated)
    {
#if !NET
        if (integrated)
            return new IntegratedApplication(virtualPath, options, logger, lifetime.StopApplication);

#endif
        return options.Recycling == SystemWebRecycling.Overlapped ? new OverlappedApplication(virtualPath, options, logger) : new ExternalApplication(virtualPath, options, logger);
    }

    void Stop()
    {
        SystemWebApplication[] stopping;
        lock (applications)
            stopping = applications.ToArray();

        Task.WaitAll(stopping.Select(a => Task.Run(a.Stop)).ToArray());
    }

}
