using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Logging;

using Microsoft.Extensions.Logging;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Extensions.DependencyInjection;

#if NET
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Options;

using ApplicationLifetime = Microsoft.Extensions.Hosting.IHostApplicationLifetime;
#else
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Abstractions.Internal;

using ApplicationLifetime = Microsoft.AspNetCore.Hosting.IApplicationLifetime;
#endif

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// The classic ASP.NET applications of one host. Registered by <c>AddSystemWeb</c>; stops its applications once the
/// host has stopped taking requests, or as the host is disposed of, if it never stopped.
/// </summary>
sealed class SystemWebRuntime : IDisposable
{

    readonly SystemWebLogs logs;
    readonly ApplicationLifetime lifetime;
    readonly List<SystemWebApplication> applications = new List<SystemWebApplication>();
    readonly IServiceProvider services;

    public SystemWebRuntime(ILoggerFactory loggerFactory, ApplicationLifetime lifetime, IServiceProvider services)
    {
        this.lifetime = lifetime;
        this.services = services;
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
        RefuseInline(application);

        HostBridge.EnsureStarted(logs);

        // after every check that may refuse the application, and before its first AppDomain, which then has it
        if (application.Threads == SystemWebThreads.ThreadPool)
            ThreadPoolMinimum.Add(application);

        application.Start();

        lock (applications)
            applications.Add(application);

        return application;
    }

    SystemWebApplication Create(string virtualPath, SystemWebApplicationOptions options) => options.Recycling == SystemWebRecycling.Overlapped ? new OverlappedApplication(virtualPath, options, logs) : new ExternalApplication(virtualPath, options, logs);

#if !NET

    /// <summary>
    /// Throws for an application to run on the thread pool when the server's threads are Kestrel's I/O threads, which its pages
    /// would then run on: a page that writes more than the connection takes at once would wait for room, on the very thread
    /// that would make it, and stand still for good. Kestrel acts on its <c>ApplicationSchedulingMode</c> as the host builds
    /// it, before the pipeline that maps the application; a server of another kind, or one that wraps Kestrel, isn't checked.
    /// </summary>
    void RefuseInline(SystemWebApplication application)
    {
        if (application.Threads == SystemWebThreads.ThreadPool && services.GetService<IServer>() is KestrelServer { Options.ApplicationSchedulingMode: SchedulingMode.Inline })
            throw new InvalidOperationException($"The ASP.NET application for {application.VirtualPath} can't have its Threads at ThreadPool, as Kestrel's ApplicationSchedulingMode is Inline: its pages would run on Kestrel's I/O threads, and one that waits for its client to take what it writes would wait for the thread it holds. Leave ApplicationSchedulingMode at Default, or the application's Threads at Dedicated.");
    }

#else

    /// <summary>
    /// Throws for an application to run on the thread pool when Kestrel's sockets run what they read on the thread that read
    /// it, as they do with <c>UnsafePreferInlineScheduling</c>: a page that waits for more of its request's body would wait for
    /// the thread it holds, as nothing more is read from the connection meanwhile, nor is it seen that the client has gone. A
    /// server of another kind, or one that wraps Kestrel, isn't checked; HTTP.sys's inline scheduling needs no check, as
    /// HTTP.sys reads a body by I/O of its own, not on the thread that a page holds.
    /// </summary>
    void RefuseInline(SystemWebApplication application)
    {
        if (application.Threads == SystemWebThreads.ThreadPool && services.GetService<IServer>()?.GetType().Namespace == "Microsoft.AspNetCore.Server.Kestrel.Core" && services.GetService<IOptions<SocketTransportOptions>>()?.Value.UnsafePreferInlineScheduling == true)
            throw new InvalidOperationException($"The ASP.NET application for {application.VirtualPath} can't have its Threads at ThreadPool, as Kestrel's sockets have UnsafePreferInlineScheduling on: its pages would run on the threads that read their requests, and one that waits for more of its request's body would wait for the thread it holds. Leave UnsafePreferInlineScheduling off, or the application's Threads at Dedicated.");
    }

#endif

    /// <summary>
    /// Stops the applications of a host that is disposed of without having stopped, most often as it failed to start once they
    /// had. <c>ApplicationStopped</c> doesn't tell of that: .NET 10's host never signals it then, nor does .NET Framework's if
    /// it failed to build its pipeline. After a stop this does nothing, as an application stops only once.
    /// </summary>
    public void Dispose() => Stop();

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
