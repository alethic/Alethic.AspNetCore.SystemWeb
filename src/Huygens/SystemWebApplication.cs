using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Huygens.Interop;

using Microsoft.Extensions.Logging;

namespace Huygens
{

    /// <summary>
    /// One classic ASP.NET application: its folder, its virtual path, and the AppDomain currently serving it. Creates
    /// the AppDomain, and another whenever ASP.NET unloads one (a <c>web.config</c> edit, say).
    /// </summary>
    sealed class SystemWebApplication
    {

        readonly ILogger logger;
        readonly object createLock = new object();
        readonly List<HostSlot> slots = new List<HostSlot>();
        HostSlot? current;
        volatile bool stopped;

        public SystemWebApplication(string virtualPath, SystemWebApplicationOptions options, ILogger logger)
        {
            if (string.IsNullOrEmpty(options.PhysicalPath))
                throw new ArgumentException("The application's physical path is required.", nameof(options));

            VirtualPath = virtualPath;
            Options = options;
            PhysicalPath = Path.GetFullPath(options.PhysicalPath).TrimEnd('\\') + '\\';
            this.logger = logger;

            if (!Directory.Exists(PhysicalPath))
                throw new DirectoryNotFoundException($"The application's folder {PhysicalPath} does not exist.");
        }

        /// <summary>The application's virtual path, for example <c>/</c> or <c>/legacy</c>.</summary>
        public string VirtualPath { get; }

        /// <summary>The application's folder, with a trailing backslash.</summary>
        public string PhysicalPath { get; }

        public SystemWebApplicationOptions Options { get; }

        /// <summary>
        /// Deploys the .NET Framework half into the application's <c>bin</c> folder and, if asked, creates the AppDomain.
        /// </summary>
        public void Start()
        {
            SystemWebAssembly.DeployTo(PhysicalPath, logger);
            if (Options.StartImmediately)
                GetHost();
        }

        /// <summary>
        /// Gets the AppDomain serving the application, creating one if there is none or the last is going. Returns
        /// <c>null</c> once the application has stopped.
        /// </summary>
        public HostSlot? GetHost()
        {
            var slot = current;
            if (slot != null && !slot.IsRetired)
                return slot;

            lock (createLock)
            {
                if (stopped)
                    return null;

                slot = current;
                if (slot != null && !slot.IsRetired)
                    return slot;

                var started = DateTime.UtcNow;
                slot = HostBridge.CreateHost(PhysicalPath, VirtualPath);
                slots.RemoveAll(s => s.Unloaded.IsCompleted);
                slots.Add(slot);
                current = slot;
                logger.LogInformation("ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} created in {Elapsed} ms.", VirtualPath, PhysicalPath, (int)(DateTime.UtcNow - started).TotalMilliseconds);
                return slot;
            }
        }

        /// <summary>
        /// Stops the application: unloads its AppDomain after its requests finish, and waits, up to
        /// <see cref="SystemWebApplicationOptions.ShutdownTimeout"/>, for every AppDomain it had to go.
        /// </summary>
        public void Stop()
        {
            HostSlot[] waiting;
            lock (createLock)
            {
                if (stopped)
                    return;

                stopped = true;
                waiting = slots.Where(s => !s.Unloaded.IsCompleted).ToArray();
            }

            if (current is { IsRetired: false } slot)
                HostBridge.StopHost(slot);

            if (!Task.WaitAll(waiting.Select(s => s.Unloaded).ToArray(), Options.ShutdownTimeout))
                logger.LogWarning("ASP.NET for {VirtualPath} did not unload within {Timeout}.", VirtualPath, Options.ShutdownTimeout);
            else
                logger.LogInformation("ASP.NET for {VirtualPath} stopped.", VirtualPath);
        }

    }

}
