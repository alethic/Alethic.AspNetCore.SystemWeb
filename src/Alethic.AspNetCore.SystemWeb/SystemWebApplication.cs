using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// One classic ASP.NET application: its folder, its virtual path, and the AppDomain currently serving it. Creates
/// the AppDomain, at start if asked and otherwise for the first request, and after ASP.NET unloads one (a
/// <c>web.config</c> edit, say), another for the next request.
/// </summary>
sealed class SystemWebApplication
{

    /// <summary>
    /// How long after a failed attempt to create an AppDomain requests get 503 instead of another attempt. Each
    /// attempt costs an AppDomain, and one that failed fails again until someone fixes the site.
    /// </summary>
    static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    readonly ILogger logger;

    // one creation at a time, held across it; taken before stateLock, never after
    readonly object createLock = new object();

    // guards the fields below it; never held across a call into ASP.NET, so Stop always gets it at once
    readonly object stateLock = new object();
    readonly List<HostSlot> slots = new List<HostSlot>();
    volatile HostSlot? current;
    bool stopped;
    Stopwatch? sinceFailure;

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

    /// <summary>
    /// The application's virtual path, for example <c>/</c> or <c>/legacy</c>.
    /// </summary>
    public string VirtualPath { get; }

    /// <summary>
    /// The application's folder, with a trailing backslash.
    /// </summary>
    public string PhysicalPath { get; }

    public SystemWebApplicationOptions Options { get; }

    /// <summary>
    /// Deploys the .NET Framework half into the application's <c>bin</c> folder and, if asked, creates the AppDomain,
    /// failing if ASP.NET cannot initialize the application.
    /// </summary>
    public void Start()
    {
        if (SystemWebAssembly.DeployTo(PhysicalPath, logger))
            logger.LogInformation("Wrote {Assembly} to {Bin}.", SystemWebAssembly.AssemblyName, Path.Combine(PhysicalPath, "bin"));

        if (Options.StartImmediately && GetHost(starting: true) is { InitializationFailed: true } slot)
        {
            // an application that cannot start fails now, not on its first request
            HostBridge.StopHost(slot);
            throw new InvalidOperationException($"ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}. The log has the details.");
        }
    }

    /// <summary>
    /// Gets the AppDomain serving the application for a request, creating one if there is none or the last is going,
    /// and throwing if that fails. Returns <c>null</c> once the application has stopped, and for a while after a
    /// failed attempt.
    /// </summary>
    public HostSlot? GetHost() => GetHost(starting: false);

    /// <summary>
    /// <see cref="GetHost()"/>, for a request or, if <paramref name="starting"/>, for <see cref="Start"/>. Only a
    /// request's attempt logs what comes of it for the application's requests: at start, a failure fails
    /// <c>MapSystemWeb</c>, and the application never gets a request.
    /// </summary>
    HostSlot? GetHost(bool starting)
    {
        var slot = current;
        if (slot != null && !slot.IsRetired)
            return slot;

        lock (createLock)
        {
            lock (stateLock)
            {
                if (stopped)
                    return null;

                slot = current;
                if (slot != null && !slot.IsRetired)
                    return slot;

                // so soon after a failure another attempt would fail too: this request, and those queued behind that
                // attempt, get 503 instead
                if (sinceFailure != null && sinceFailure.Elapsed < RetryDelay)
                    return null;
            }

            var started = DateTime.UtcNow;
            try
            {
                RestoreShim();
                slot = HostBridge.CreateHost(PhysicalPath, VirtualPath);
            }
            catch (Exception e)
            {
                lock (stateLock)
                    sinceFailure = Stopwatch.StartNew();

                if (starting)
                    logger.LogError(e, "Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed.", VirtualPath, PhysicalPath);
                else
                    logger.LogError(e, "Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed; requests get 503 for the next {Seconds} s.", VirtualPath, PhysicalPath, RetryDelay.TotalSeconds);

                throw;
            }

            bool stopping;
            lock (stateLock)
            {
                // known to Stop either way, which waits for it to unload
                slots.RemoveAll(s => s.Unloaded.IsCompleted);
                slots.Add(slot);

                stopping = stopped;
                if (!stopping)
                {
                    current = slot;
                    sinceFailure = null;
                }
            }

            if (stopping)
            {
                // the application stopped while this AppDomain was being created
                HostBridge.StopHost(slot);
                return null;
            }

            logger.LogInformation("ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} created in {Elapsed} ms.", VirtualPath, PhysicalPath, (int)(DateTime.UtcNow - started).TotalMilliseconds);

            // at start, Start unloads it and fails instead
            if (slot.InitializationFailed && !starting)
                logger.LogWarning("ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it unloads the AppDomain.", VirtualPath, PhysicalPath);

            return slot;
        }
    }

    /// <summary>
    /// Puts the .NET Framework half back in <c>bin</c> before an AppDomain is created, should a deployment have
    /// removed or replaced it. The AppDomain before has gone or is going by then, so writing to <c>bin</c> recycles
    /// nothing that serves requests.
    /// </summary>
    void RestoreShim()
    {
        // a deployment that swapped the folder out has its reasons: making it again would only leave a bin behind
        if (!Directory.Exists(PhysicalPath))
            return;

        var bin = Path.Combine(PhysicalPath, "bin");
        try
        {
            if (SystemWebAssembly.DeployTo(PhysicalPath, logger))
                logger.LogWarning("Wrote {Assembly} to {Bin} again: something, a deployment say, had removed or replaced it.", SystemWebAssembly.AssemblyName, bin);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // bin may be read-only; if what it holds can't serve, creating the AppDomain fails and says why
            logger.LogWarning(e, "Writing {Assembly} to {Bin} failed.", SystemWebAssembly.AssemblyName, bin);
        }
    }

    /// <summary>
    /// Stops the application: unloads its AppDomain after its requests finish, and waits, up to
    /// <see cref="SystemWebApplicationOptions.ShutdownTimeout"/> in all, for every AppDomain it had to go, one still
    /// being created included.
    /// </summary>
    public void Stop()
    {
        var stopwatch = Stopwatch.StartNew();
        HostSlot? last;
        lock (stateLock)
        {
            if (stopped)
                return;

            stopped = true;
            last = current;
        }

        if (last is { IsRetired: false })
            HostBridge.StopHost(last);

        // a creation under way unloads what it creates, once it sees stopped; it has what time is left to finish
        var created = Monitor.TryEnter(createLock, Remaining(stopwatch));
        if (created)
            Monitor.Exit(createLock);

        HostSlot[] waiting;
        lock (stateLock)
            waiting = slots.Where(s => !s.Unloaded.IsCompleted).ToArray();

        if (!created)
            logger.LogWarning("An ASP.NET AppDomain for {VirtualPath} was still being created after {Timeout}; it will unload once created.", VirtualPath, Options.ShutdownTimeout);
        else if (!Task.WaitAll(waiting.Select(s => s.Unloaded).ToArray(), Remaining(stopwatch)))
            logger.LogWarning("ASP.NET for {VirtualPath} did not unload within {Timeout}.", VirtualPath, Options.ShutdownTimeout);
        else
            logger.LogInformation("ASP.NET for {VirtualPath} stopped.", VirtualPath);
    }

    /// <summary>
    /// What is left of <see cref="SystemWebApplicationOptions.ShutdownTimeout"/>, counted from the start of stopping.
    /// </summary>
    TimeSpan Remaining(Stopwatch stopwatch)
    {
        if (Options.ShutdownTimeout == Timeout.InfiniteTimeSpan)
            return Timeout.InfiniteTimeSpan;

        var remaining = Options.ShutdownTimeout - stopwatch.Elapsed;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

}
