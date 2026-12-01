using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Huygens.Interop;

using Microsoft.Extensions.Logging;

#if NET
using ApplicationLifetime = Microsoft.Extensions.Hosting.IHostApplicationLifetime;
#else
using ApplicationLifetime = Microsoft.AspNetCore.Hosting.IApplicationLifetime;
#endif

namespace Huygens
{

    /// <summary>
    /// The classic ASP.NET applications of one host. Registered by <c>AddSystemWeb</c>; stops its applications once the
    /// host has stopped taking requests.
    /// </summary>
    sealed class SystemWebRuntime
    {

        readonly ILoggerFactory loggerFactory;
        readonly ILogger logger;
        readonly List<SystemWebApplication> applications = new List<SystemWebApplication>();

        public SystemWebRuntime(ILoggerFactory loggerFactory, ApplicationLifetime lifetime)
        {
            this.loggerFactory = loggerFactory;
            logger = loggerFactory.CreateLogger("Huygens");

            // after the server has stopped, so no new request arrives while ASP.NET unloads
            lifetime.ApplicationStopped.Register(Stop);
        }

        /// <summary>
        /// Adds an application, starting the .NET Framework side if this is the first in the process.
        /// </summary>
        public SystemWebApplication AddApplication(string virtualPath, SystemWebApplicationOptions options)
        {
            HostBridge.EnsureStarted(loggerFactory);

            var application = new SystemWebApplication(virtualPath, options, logger);
            application.Start();

            lock (applications)
                applications.Add(application);

            return application;
        }

        void Stop()
        {
            SystemWebApplication[] stopping;
            lock (applications)
                stopping = applications.ToArray();

            Task.WaitAll(stopping.Select(a => Task.Run(a.Stop)).ToArray());
        }

    }

}
