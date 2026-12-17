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
/// One classic ASP.NET application: its folder, its virtual path, its app ID, and the AppDomain currently serving it.
/// Creates the AppDomain, at start if asked and otherwise for the first request, and after ASP.NET unloads one (a
/// <c>web.config</c> edit, say), another for the next request, under the same app ID. An integrated application it starts
/// in the host's own AppDomain instead, once, and stops the host if the application ends before it.
/// </summary>
sealed class SystemWebApplication
{

    /// <summary>
    /// How long after a failed attempt to create an AppDomain, or after creating one in which ASP.NET could not
    /// initialize hosting, which it unloads after a request, requests get 503 instead of another attempt. Each attempt
    /// costs an AppDomain, and one that failed fails again until someone fixes the site.
    /// </summary>
    static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How many new AppDomains in a row may begin to unload as they are created, each let go and the next created at
    /// once, before the request that wanted one gets 503, and the application's requests get 503 for
    /// <see cref="RetryDelay"/>. One is a change made while it was created, a deployment's say; start-up code that
    /// changes what ASP.NET watches, or unloads the AppDomain itself, has every one go, and each costs an AppDomain.
    /// </summary>
    const int MaxAbandoned = 3;

    /// <summary>
    /// How long the application waits for its last AppDomain, still registered under the app ID they share, to leave
    /// ASP.NET's table, from the first attempt that found it there, before requests get 503 until it has left. The host
    /// asks for a new AppDomain once ASP.NET has stopped the last, which it does only after taking it out, so this is
    /// rare: one a host before this one left, say, which ASP.NET keeps there while it waits out file changes, as long as
    /// httpRuntime's <c>waitChangeNotification</c> and <c>maxWaitChangeNotification</c> say.
    /// </summary>
    static readonly TimeSpan PreviousTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How often, meanwhile, it looks again.
    /// </summary>
    static readonly TimeSpan PreviousPoll = TimeSpan.FromMilliseconds(20);

    readonly ILogger logger;
    readonly Action stopHost;

    // one creation at a time, held across it; taken before stateLock, never after
    readonly object createLock = new object();

    // since the first attempt found the last AppDomain still registered, while every attempt since has; under createLock
    Stopwatch? previousSince;

    // guards the fields below it; never held across a call into ASP.NET, so Stop always gets it at once
    readonly object stateLock = new object();
    readonly List<HostSlot> slots = new List<HostSlot>();
    volatile HostSlot? current;
    bool stopped;
    Stopwatch? sinceFailure;

    // whether the one start in the host's AppDomain has been made, whatever came of it
    bool startedIntegrated;

    public SystemWebApplication(string virtualPath, SystemWebApplicationOptions options, bool integrated, ILogger logger, Action stopHost)
    {
        if (string.IsNullOrEmpty(options.PhysicalPath))
            throw new ArgumentException("The application's physical path is required.", nameof(options));

        VirtualPath = virtualPath;
        Options = options;
        Integrated = integrated;
        PhysicalPath = Path.GetFullPath(options.PhysicalPath).TrimEnd('\\') + '\\';
        this.logger = logger;
        this.stopHost = stopHost;

        if (!Directory.Exists(PhysicalPath))
            throw new DirectoryNotFoundException($"The application's folder {PhysicalPath} does not exist.");

#if !NET
        if (Integrated)
            RefuseToServeHost();
#endif
    }

#if !NET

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

#endif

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
    /// Whether the application runs in the host's own AppDomain, rather than in external ones, which ASP.NET creates.
    /// Only a .NET Framework host maps one that does.
    /// </summary>
    public bool Integrated { get; }

    /// <summary>
    /// The app ID every AppDomain of the application runs under, from <see cref="Start"/> on.
    /// </summary>
    public string AppId { get; private set; } = "";

    /// <summary>
    /// Takes the application's app ID and, if asked, creates the AppDomain, failing if ASP.NET cannot initialize the
    /// application.
    /// </summary>
    public void Start()
    {
#if !NET
        AppDomainUse.Claim(Integrated);

#endif

        AppId = AppIds.Take(PhysicalPath, VirtualPath);
        logger.LogInformation("{VirtualPath} at {PhysicalPath} is ASP.NET application {AppId}.", VirtualPath, PhysicalPath, AppId);

        try
        {
            if (!Options.StartImmediately)
                return;

            var slot = GetHost(starting: true);
            if (slot is { InitializationFailed: true })
            {
                // an application that cannot start fails now, not on its first request
                HostBridge.StopHost(slot);
                throw new InvalidOperationException($"ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}. The log has the details.");
            }

            if (Integrated && slot != null)
            {
                // nothing can start it again, as the next request would start one ASP.NET created
                if (slot.IsRetired)
                    throw new InvalidOperationException($"The ASP.NET application for {VirtualPath} at {PhysicalPath} ended as it started. Does its start-up unload its AppDomain?");

                StopHostWith(slot);
            }
        }
        catch
        {
            // never mapped, so never stopped
            AppIds.Release(AppId);
            throw;
        }
    }

    /// <summary>
    /// Gets the AppDomain serving the application for a request, creating one if there is none or the last is going,
    /// and throwing if that fails. Returns <c>null</c> once the application has stopped; for a while after a failed
    /// attempt, after new AppDomains kept unloading as they were created, or after one in which ASP.NET could not
    /// initialize hosting has answered a request and gone; and while the last AppDomain is still registered under the
    /// app ID once it has been waited for.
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

                // ended, or never started: the host is stopping
                if (startedIntegrated)
                    return null;

                startedIntegrated = Integrated;
            }

            var started = DateTime.UtcNow;
            try
            {
                slot = CreateHost();
            }
            catch (Exception e)
            {
                lock (stateLock)
                    sinceFailure = Stopwatch.StartNew();

                if (Integrated)
                {
                    logger.LogError(e, "Starting the ASP.NET application for {VirtualPath} at {PhysicalPath} in the host's AppDomain failed.", VirtualPath, PhysicalPath);

                    // at start, the failure fails MapSystemWeb
                    if (!starting)
                        StopHost();
                }
                else if (starting)
                    logger.LogError(e, "Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed.", VirtualPath, PhysicalPath);
                else
                    logger.LogError(e, "Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed; requests get 503 for the next {Seconds} s.", VirtualPath, PhysicalPath, RetryDelay.TotalSeconds);

                throw;
            }

            // none to call yet, which CreateHost has said why, or the application stopped
            if (slot == null)
                return null;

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

                    // ASP.NET unloads an AppDomain whose hosting it could not initialize as soon as it has answered a
                    // request, and the next fails the same way: once it has, requests get 503 until RetryDelay after this
                    // one was created, rather than each costing an AppDomain
                    sinceFailure = slot.HostingInitFailed ? Stopwatch.StartNew() : null;
                }
            }

            if (stopping)
            {
                // the application stopped while this AppDomain was being created
                HostBridge.StopHost(slot);
                return null;
            }

            if (Integrated)
            {
                logger.LogInformation("ASP.NET application for {VirtualPath} at {PhysicalPath} started in the host's AppDomain in {Elapsed} ms.", VirtualPath, PhysicalPath, (int)(DateTime.UtcNow - started).TotalMilliseconds);

                if (!starting)
                {
                    if (slot.InitializationFailed)
                        logger.LogWarning("ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it ends the application, which stops the host.", VirtualPath, PhysicalPath);

                    StopHostWith(slot);
                }

                return slot;
            }

            logger.LogInformation("ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} created in {Elapsed} ms.", VirtualPath, PhysicalPath, (int)(DateTime.UtcNow - started).TotalMilliseconds);

            // at start, Start unloads it and fails instead
            if (slot.HostingInitFailed && !starting)
                logger.LogWarning("ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it unloads the AppDomain, which it does after the first; then requests get 503 until {Seconds} s after this attempt, rather than each creating another AppDomain.", VirtualPath, PhysicalPath, RetryDelay.TotalSeconds);
            else if (slot.InitializationFailed && !starting)
                logger.LogWarning("ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it unloads the AppDomain.", VirtualPath, PhysicalPath);

            return slot;
        }
    }

    /// <summary>
    /// Creates an AppDomain, or returns <c>null</c> if there is none to call yet; nothing has failed then. While the last
    /// one is still registered under the app ID, waits for it to leave ASP.NET's table, up to
    /// <see cref="PreviousTimeout"/> from the first attempt that found it there, whichever request made it: so the
    /// requests queued behind the one that waited get 503 at once, rather than each waiting as long again, until it has
    /// left. The application never moves to another app ID, which would cost it its compiled output. A new AppDomain that
    /// begins to unload as it is created is let go, and another created at once, up to <see cref="MaxAbandoned"/> in a
    /// row. Once the application has stopped, no other attempt follows the one under way, which is all Stop waits for.
    /// </summary>
    HostSlot? CreateHost()
    {
        if (Integrated)
            return HostBridge.StartIntegrated(PhysicalPath, VirtualPath, AppId);

        var waited = false;
        var abandoned = 0;
        while (true)
        {
            var slot = HostBridge.CreateHost(PhysicalPath, VirtualPath, AppId, out var letGo);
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
                lock (stateLock)
                    sinceFailure = Stopwatch.StartNew();

                logger.LogWarning("The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} began to unload as it was created {Count} times in a row, so requests get 503 for the next {Seconds} s. Does the application's start-up change its bin, App_Code, App_Browsers or web.config, or unload its AppDomain?", VirtualPath, PhysicalPath, abandoned, RetryDelay.TotalSeconds);
                return null;
            }

            if (previousSince == null)
            {
                previousSince = Stopwatch.StartNew();
                logger.LogInformation("The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still registered under app ID {AppId}; waiting up to {Seconds} s for it to go.", VirtualPath, PhysicalPath, AppId, PreviousTimeout.TotalSeconds);
            }

            if (previousSince.Elapsed >= PreviousTimeout)
            {
                // said once, by the request that waited
                if (waited)
                    logger.LogWarning("The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} was still registered under app ID {AppId} after {Seconds} s, so no new one was created; requests get 503 until it goes.", VirtualPath, PhysicalPath, AppId, PreviousTimeout.TotalSeconds);

                return null;
            }

            waited = true;
            Thread.Sleep(PreviousPoll);
        }
    }

    /// <summary>
    /// Stops the host once the integrated application begins to end, unless the host is what ends it. No
    /// other can start in the process, which would answer 503 from then on.
    /// </summary>
    void StopHostWith(HostSlot slot) => slot.Retired.ContinueWith(_ =>
    {
        if (IsStopped)
            return;

        logger.LogCritical("The ASP.NET application for {VirtualPath} at {PhysicalPath} is ending, and can't start again in this process, so the host is stopping. The log has ASP.NET's reason.", VirtualPath, PhysicalPath);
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
            logger.LogError(e, "Stopping the host failed.");
        }
    }

    bool IsStopped
    {
        get
        {
            lock (stateLock)
                return stopped;
        }
    }

    /// <summary>
    /// Stops the application: unloads its AppDomain after its requests finish, and waits, up to
    /// <see cref="SystemWebApplicationOptions.ShutdownTimeout"/> in all, for every AppDomain it had to go, one still
    /// being created included. Then gives back its app ID, for an application on the same folder and path to take.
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

        try
        {
            if (last is { IsRetired: false })
                HostBridge.StopHost(last);

            // a creation under way makes no other attempt and unloads what it creates, once it sees stopped; it has what
            // time is left to finish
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
        finally
        {
            // one that takes it while an AppDomain of this one is still registered waits for it to go
            AppIds.Release(AppId);
        }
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
