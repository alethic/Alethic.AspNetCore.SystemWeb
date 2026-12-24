using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Logging;

using Microsoft.AspNetCore.Http;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// One classic ASP.NET application: its folder, its virtual path, its app ID, and the AppDomain currently serving it.
/// Starts it, as the host does or for its first request; finds each request its AppDomain; and stops it. Where that
/// AppDomain comes from, and what follows when it goes, is for the ways to host an application that derive from this.
/// </summary>
abstract class SystemWebApplication
{

    /// <summary>
    /// How long after a failed attempt to start the application in an AppDomain, or after starting it in one in which
    /// ASP.NET could not initialize hosting, which it unloads after a request, requests get 503 instead of another attempt.
    /// Each attempt costs an AppDomain, and one that failed fails again until someone fixes the site.
    /// </summary>
    protected static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long requests get 503 before another has the host look again, when there is no AppDomain to call yet although
    /// nothing has failed.
    /// </summary>
    static readonly TimeSpan LookAgainDelay = TimeSpan.FromSeconds(1);

    // for a request that finds no AppDomain
    readonly SemaphoreSlim finding = new SemaphoreSlim(1, 1);

    // guards the fields below it; never held across a call into ASP.NET, so Stop always gets it at once
    readonly object stateLock = new object();
    readonly List<HostSlot> slots = new List<HostSlot>();
    volatile HostSlot? current;
    bool stopped;
    Stopwatch? sinceThreadsTaken;
    Stopwatch? sinceQueueFull;
    Stopwatch? sinceNoThread;
    int noThreads;
    Stopwatch? sinceFailed;
    int failed;

    // when, by the clock, a request that finds no AppDomain may have the application start in another
    readonly Stopwatch clock = Stopwatch.StartNew();
    TimeSpan nextAttempt;

    // whether the log says which threads run the application's requests, as it does once; guarded by CreateLock
    bool threadsLogged;

    // the functions that give each request's values, as they were when the application was mapped
    readonly KeyValuePair<string, Func<HttpContext, object?>>[] requestValues;

    protected SystemWebApplication(string virtualPath, SystemWebApplicationOptions options, SystemWebLogs logs)
    {
        if (string.IsNullOrEmpty(options.PhysicalPath))
            throw new ArgumentException("The application's physical path is required.", nameof(options));
        if (options.UploadReadAheadSize < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.UploadReadAheadSize, "The application's UploadReadAheadSize can't be negative.");
        if (options.MinPoolThreads > 0 && options.Threads == SystemWebThreads.Dedicated)
            throw new InvalidOperationException($"The ASP.NET application for {virtualPath} can't have a MinPoolThreads of {options.MinPoolThreads} with its Threads at Dedicated: the option has the thread pool start threads for pages that run on it, and the application's run on dedicated threads. Set its Threads to ThreadPool, or leave MinPoolThreads at 0.");
#if NET
        if (options.Threads == SystemWebThreads.ThreadPool && IntPtr.Size == 4)
            throw new InvalidOperationException($"The ASP.NET application for {virtualPath} can't have its Threads at ThreadPool in a 32-bit process: .NET Framework commits all the stack of a .NET 10 thread that enters it, 1.5 MB, and some 550 of them take all the address space. Leave its Threads at Dedicated, whose threads have half a megabyte, or run the host as a 64-bit process.");
#endif

        // what was checked is what runs, whatever becomes of the dictionary
        requestValues = options.RequestValues.ToArray();
        foreach (var value in requestValues)
        {
            if (value.Key.Length == 0)
                throw new ArgumentException($"A request value for the classic ASP.NET application at {virtualPath} has an empty name.", nameof(options));
            if (value.Value == null)
                throw new ArgumentException($"The request value \"{value.Key}\" for the classic ASP.NET application at {virtualPath} is null: give it a function, which may return null for a request without the value.", nameof(options));
        }

        // encoded once, for every AppDomain of the application's
        var applicationValues = options.ApplicationValues.ToArray();
        foreach (var value in applicationValues)
        {
            if (value.Key.Length == 0)
                throw new ArgumentException($"An application value for the classic ASP.NET application at {virtualPath} has an empty name.", nameof(options));
            if (ApplicationValueNames.IsReserved(value.Key))
                throw new ArgumentException($"The application value \"{value.Key}\" for the classic ASP.NET application at {virtualPath} can't be given: ASP.NET or the .NET Framework keeps an AppDomain's own data or settings under that name.", nameof(options));
            if (ApplicationValueNames.IsKeptForAspNet(value.Key))
                throw new ArgumentException($"The application value \"{value.Key}\" for the classic ASP.NET application at {virtualPath} can't be given: names that begin with \".\" are kept for ASP.NET's own.", nameof(options));
        }

        var block = ValueWriter.Write(applicationValues, (name, reason, inner) => new ArgumentException($"The application value \"{name}\" for the classic ASP.NET application at {virtualPath} {reason}", nameof(options), inner));
        ApplicationValues = block.Length > 4 ? block : null;

        VirtualPath = virtualPath;
        Options = options;
        Threads = options.Threads;
        MinPoolThreads = options.MinPoolThreads;
        PhysicalPath = Path.GetFullPath(options.PhysicalPath).TrimEnd('\\') + '\\';
        Logs = logs;

        if (!Directory.Exists(PhysicalPath))
            throw new DirectoryNotFoundException($"The application's folder {PhysicalPath} does not exist.");
    }

    /// <summary>
    /// The name the application is registered under, by which it may be mapped anywhere; <c>null</c> for one mapped with its
    /// folder.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// The application's virtual path, for example <c>/</c> or <c>/legacy</c>: its own root, to ASP.NET, wherever it is mapped.
    /// </summary>
    public string VirtualPath { get; }

    /// <summary>
    /// The application's folder, with a trailing backslash.
    /// </summary>
    public string PhysicalPath { get; }

    public SystemWebApplicationOptions Options { get; }

    /// <summary>
    /// The application's values, as <see cref="ValueWriter"/> wrote them when it was mapped, for every AppDomain it has;
    /// <c>null</c> for none.
    /// </summary>
    public byte[]? ApplicationValues { get; }

    /// <summary>
    /// Which threads run the application's requests in ASP.NET, as <see cref="SystemWebApplicationOptions.Threads"/> said when
    /// the application was mapped: what was checked then is what runs.
    /// </summary>
    public SystemWebThreads Threads { get; }

    /// <summary>
    /// How many worker threads the application asks the host's thread pool to start without delay, as
    /// <see cref="SystemWebApplicationOptions.MinPoolThreads"/> said when the application was mapped.
    /// </summary>
    public int MinPoolThreads { get; }

    /// <summary>
    /// The app ID every AppDomain of the application runs under, from <see cref="Start"/> on.
    /// </summary>
    public string AppId { get; private set; } = "";

    /// <summary>
    /// The host's logs, which have the application's lines, and its requests'.
    /// </summary>
    public SystemWebLogs Logs { get; }

    protected ApplicationLog Log => Logs.Applications;

    /// <summary>
    /// Runs the application's request functions for <paramref name="context"/>, and writes what they give as a block of
    /// values for the request to carry; <c>null</c> if the application has none. What a function throws comes out of this,
    /// and so does <see cref="InvalidOperationException"/> for a value that can't cross.
    /// </summary>
    public byte[]? WriteRequestValues(HttpContext context)
    {
        if (requestValues.Length == 0)
            return null;

        var values = new KeyValuePair<string, object?>[requestValues.Length];
        for (var i = 0; i < values.Length; i++)
            values[i] = new KeyValuePair<string, object?>(requestValues[i].Key, requestValues[i].Value(context));

        return ValueWriter.Write(values, (name, reason, inner) => new InvalidOperationException($"The request value \"{name}\" for the classic ASP.NET application at {VirtualPath} {reason}", inner));
    }

    /// <summary>
    /// Held across each creation of an AppDomain, and what follows before that serves: one at a time, for which a request
    /// that finds none waits. Taken before the lock on the application's state, never after.
    /// </summary>
    protected object CreateLock { get; } = new object();

    /// <summary>
    /// Takes the application's app ID and, if asked, starts the application in an AppDomain, failing if ASP.NET cannot
    /// initialize it, or if none of those created for it lasts. One that has to wait too long for its last AppDomain to go
    /// starts without one, as its requests get one once that has.
    /// </summary>
    public void Start()
    {
        AppId = AppIds.Take(PhysicalPath, VirtualPath);
        Log.Started(VirtualPath, PhysicalPath, AppId);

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
        }
        catch
        {
            // never mapped, so never stopped
            AppIds.Release(AppId);
            throw;
        }
    }

    /// <summary>
    /// Gets the AppDomain serving the application for a request, starting the application in one if there is none or the
    /// last is going, and throwing if that fails. Returns <c>null</c> once the application has stopped; for a while after a
    /// failed attempt, or after an AppDomain in which ASP.NET could not initialize hosting has answered a request and gone;
    /// and when there is none to call yet for a reason of the application's way of hosting.
    /// </summary>
    /// <remarks>
    /// The application starts on one of <see cref="ApplicationThreads"/>, as that may take long, and the requests that come
    /// meanwhile wait for it without one. Nor do those take one that get <c>null</c>, every one of a busy site's until it is
    /// fixed.
    /// </remarks>
    public async ValueTask<HostSlot?> GetHostAsync()
    {
        if (current is { IsRetired: false } slot)
            return slot;

        await finding.WaitAsync();
        try
        {
            // the one before may have had it start
            if (current is { IsRetired: false } started)
                return started;

            if (!MayStart)
                return null;

            Task<HostSlot?> start;
            try
            {
                start = ApplicationThreads.StartAsync(() => GetHost(starting: false));
            }
            catch (Exception e)
            {
                OnNoThread(e);
                throw;
            }

            return await start;
        }
        finally
        {
            finding.Release();
        }
    }

    /// <summary>
    /// Says in the log, once a minute at most, that no thread could be started to start the application on, and how often that
    /// was since: nothing backs off, as nothing has failed to start, so each request that finds no AppDomain tries again.
    /// </summary>
    void OnNoThread(Exception e)
    {
        int count;
        lock (stateLock)
        {
            count = ++noThreads;
            if (sinceNoThread != null && sinceNoThread.Elapsed < TimeSpan.FromMinutes(1))
                return;

            sinceNoThread = Stopwatch.StartNew();
            noThreads = 0;
        }

        Logs.Threads.NoThread(e, VirtualPath, PhysicalPath, count);
    }

    /// <summary>
    /// Whether a request that finds no AppDomain may have the application start in another: not so soon after a failure that
    /// the attempt would fail too.
    /// </summary>
    bool MayStart
    {
        get
        {
            lock (stateLock)
                return !stopped && clock.Elapsed >= nextAttempt;
        }
    }

    /// <summary>
    /// Gets the AppDomain for a request, as <see cref="GetHostAsync"/> says, or, if <paramref name="starting"/>, for
    /// <see cref="Start"/>. Only a request's attempt logs what comes of it for the application's requests: at start, a failure
    /// fails <c>MapSystemWeb</c>, and the application never gets a request.
    /// </summary>
    HostSlot? GetHost(bool starting)
    {
        var slot = current;
        if (slot != null && !slot.IsRetired)
            return slot;

        lock (CreateLock)
        {
            lock (stateLock)
            {
                if (stopped)
                    return null;

                slot = current;
                if (slot != null && !slot.IsRetired)
                    return slot;
            }

            var started = DateTime.UtcNow;
            try
            {
                slot = CreateHost(starting);
            }
            catch (Exception e)
            {
                BackOff(RetryDelay);
                OnCreateFailed(e, starting);
                throw;
            }

            // none to call yet, which CreateHost has said why, or the application stopped
            if (slot == null)
            {
                BackOff(LookAgainDelay);
                return null;
            }

            bool stopping;
            lock (stateLock)
            {
                // known to Stop either way
                Track(slot);
                stopping = stopped;
                if (!stopping)
                {
                    current = slot;

                    // ASP.NET unloads an AppDomain whose hosting it could not initialize as soon as it has answered a
                    // request, and the next fails the same way: once it has, requests get 503 until RetryDelay after this
                    // one was created, rather than each costing an AppDomain
                    nextAttempt = slot.HostingInitFailed ? clock.Elapsed + RetryDelay : default;
                }
            }

            if (stopping)
            {
                // the application stopped while this AppDomain was being created
                HostBridge.StopHost(slot);
                return null;
            }

            OnCreated(slot, starting, DateTime.UtcNow - started);
            if (!threadsLogged && !slot.InitializationFailed)
            {
                threadsLogged = true;
                LogThreads();
            }

            return slot;
        }
    }

    /// <summary>
    /// Says which threads run the application's requests, once ASP.NET has come up for it, and has set the thread pool's
    /// limits as it does on .NET Framework, and the library has put back what it lowered. On a .NET Framework host the limits
    /// are ASP.NET's of the moment should another AppDomain be coming up just then: they are read as the line is written.
    /// </summary>
    void LogThreads()
    {
        if (Threads == SystemWebThreads.Dedicated)
        {
            Logs.Threads.OnDedicatedThreads(VirtualPath, PhysicalPath, Options.MaxConcurrentThreads);
            return;
        }

        ThreadPool.GetMinThreads(out var minimum, out _);
        ThreadPool.GetMaxThreads(out var maximum, out _);
#if NET
        const string Pool = ".NET 10's thread pool";
#else
        const string Pool = "the .NET Framework thread pool";
#endif
        Logs.Threads.OnThreadPool(VirtualPath, PhysicalPath, Options.MaxConcurrentThreads, Pool, minimum, maximum, SystemWebApplicationOptions.ProcessorCount, MinPoolThreads, ThreadPoolMinimum.Most);
    }

    /// <summary>
    /// Has requests that find no AppDomain get 503 for some time from now, or longer if it was to be, instead of starting
    /// another attempt.
    /// </summary>
    protected void BackOff(TimeSpan delay)
    {
        lock (stateLock)
        {
            var next = clock.Elapsed + delay;
            if (next > nextAttempt)
                nextAttempt = next;
        }
    }

    protected bool IsStopped
    {
        get
        {
            lock (stateLock)
                return stopped;
        }
    }

    /// <summary>
    /// Has <see cref="Stop"/> wait for a new AppDomain to unload, whatever comes of it.
    /// </summary>
    protected void Track(HostSlot slot)
    {
        slot.LimitThreads(Options.MaxConcurrentThreads);
        lock (stateLock)
        {
            slots.RemoveAll(s => s.Unloaded.IsCompleted);
            slots.Add(slot);
        }
    }

    /// <summary>
    /// Says in the log, once a minute at most, that a request has to wait as the application has all the threads it may have at
    /// once: perhaps all of them wait for something that never comes.
    /// </summary>
    public void OnThreadsTaken()
    {
        if (IsMinuteSince(ref sinceThreadsTaken))
            Logs.Threads.ThreadsTaken(VirtualPath, PhysicalPath, Options.MaxConcurrentThreads);
    }

    /// <summary>
    /// Says in the log what error ASP.NET answered a request with, if the application left it one: at Error once a minute at
    /// most, with how many failed since, as an application that fails on every request would fill the log; at Debug, one that
    /// says the request was at fault, a page that isn't there say, and one whose client has gone, which may be why, as when a
    /// flush throws once ASP.NET has been told so.
    /// </summary>
    public void OnFailed(RequestState state)
    {
        if (state.Error == null)
            return;

        var error = new FrameworkException(state.Error);
        var method = state.Context.Request.Method;
        if (state.ErrorStatus < 500)
        {
            state.Log.RequestAtFault(error, VirtualPath, PhysicalPath, method, state.Path, state.ErrorStatus);
            return;
        }

        if (state.HasLostClient)
        {
            state.Log.FailedForGoneClient(error, VirtualPath, PhysicalPath, method, state.Path);
            return;
        }

        int count;
        lock (stateLock)
        {
            count = ++failed;
            if (sinceFailed != null && sinceFailed.Elapsed < TimeSpan.FromMinutes(1))
                return;

            sinceFailed = Stopwatch.StartNew();
            failed = 0;
        }

        state.Log.ApplicationFailed(error, VirtualPath, PhysicalPath, method, state.Path, state.Context.Response.StatusCode, count);
    }

    /// <summary>
    /// Says in the log, once a minute at most, that a request gets 503 as so many wait for a thread already.
    /// </summary>
    public void OnQueueFull(int limit)
    {
        if (IsMinuteSince(ref sinceQueueFull))
            Logs.Threads.QueueFull(VirtualPath, PhysicalPath, limit);
    }

    /// <summary>
    /// Whether a minute has passed since <paramref name="since"/>, if it was set, which it is anew then.
    /// </summary>
    bool IsMinuteSince(ref Stopwatch? since)
    {
        lock (stateLock)
        {
            if (since != null && since.Elapsed < TimeSpan.FromMinutes(1))
                return false;

            since = Stopwatch.StartNew();
            return true;
        }
    }

    /// <summary>
    /// Whether an AppDomain serves the application, which has not stopped.
    /// </summary>
    protected bool IsServing(HostSlot slot)
    {
        lock (stateLock)
            return !stopped && current == slot && !slot.IsRetired;
    }

    /// <summary>
    /// Has an AppDomain serve the application from now on, in place of the one that does. Returns <c>false</c>, and changes
    /// nothing, if the application has stopped, or ASP.NET has decided to unload that AppDomain too.
    /// </summary>
    protected bool TryServe(HostSlot slot)
    {
        lock (stateLock)
        {
            if (stopped || slot.IsLeaving || slot.IsRetired)
                return false;

            current = slot;
            nextAttempt = default;
            return true;
        }
    }

    /// <summary>
    /// Has an AppDomain serve the application no longer, and starts to unload it, once its requests have finished. Requests
    /// that then find none wait for the next.
    /// </summary>
    protected void LetGo(HostSlot slot)
    {
        lock (stateLock)
        {
            if (current == slot)
                current = null;
        }

        HostBridge.StopHost(slot);
    }

    /// <summary>
    /// Notes that ASP.NET has decided to unload an AppDomain, so that <see cref="TryServe"/> refuses it from now on. Returns
    /// whether it serves the application already.
    /// </summary>
    protected bool MarkLeaving(HostSlot slot)
    {
        lock (stateLock)
        {
            slot.IsLeaving = true;
            return IsServing(slot);
        }
    }

    /// <summary>
    /// Starts the application in an AppDomain, for a request or, if <paramref name="starting"/>, for <see cref="Start"/>, or
    /// returns <c>null</c> if there is none to call, having logged why unless the application has stopped; nothing has failed
    /// then. Throws if it fails. One call at a time.
    /// </summary>
    protected abstract HostSlot? CreateHost(bool starting);

    /// <summary>
    /// <see cref="CreateHost"/> threw, for a request or, if <paramref name="starting"/>, for <see cref="Start"/>, which fails
    /// with it too.
    /// </summary>
    protected abstract void OnCreateFailed(Exception exception, bool starting);

    /// <summary>
    /// The application is served by a new AppDomain, started for a request or, if <paramref name="starting"/>, for
    /// <see cref="Start"/>, which unloads it and fails instead if ASP.NET could not initialize the application.
    /// </summary>
    protected abstract void OnCreated(HostSlot slot, bool starting, TimeSpan elapsed);

    /// <summary>
    /// Stops the application: unloads its AppDomain after its requests finish, and waits, up to
    /// <see cref="SystemWebApplicationOptions.ShutdownTimeout"/> in all, for every AppDomain it had to go, one still
    /// being created included. Then gives back its app ID, for an application on the same folder and path to take.
    /// </summary>
    public void Stop()
    {
        var stopwatch = Stopwatch.StartNew();
        HostSlot? last;
        int running;
        lock (stateLock)
        {
            if (stopped)
                return;

            stopped = true;
            last = current;
            running = slots.Where(s => !s.Unloaded.IsCompleted).Sum(s => s.Active);
        }

        try
        {
            if (running > 0)
                Log.Stopping(VirtualPath, PhysicalPath, running, Options.ShutdownTimeout);

            if (last is { IsRetired: false })
                HostBridge.StopHost(last);

            // a creation under way makes no other attempt and unloads what it creates, once it sees stopped; it has what
            // time is left to finish
            var created = Monitor.TryEnter(CreateLock, Remaining(stopwatch));
            if (created)
                Monitor.Exit(CreateLock);

            HostSlot[] waiting;
            lock (stateLock)
                waiting = slots.Where(s => !s.Unloaded.IsCompleted).ToArray();

            if (!created)
                Log.StillCreating(VirtualPath, PhysicalPath, Options.ShutdownTimeout);
            else if (!Task.WaitAll(waiting.Select(s => s.Unloaded).ToArray(), Remaining(stopwatch)))
                LogNotUnloaded(waiting);
            else
                Log.Stopped(VirtualPath, PhysicalPath, stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            // one that takes it while an AppDomain of this one is still registered waits for it to go
            AppIds.Release(AppId);
        }
    }

    /// <summary>
    /// Says of each AppDomain that is still there what keeps it, as far as the host can see: calls into it, of the requests
    /// that run in ASP.NET; or, when there are none, ASP.NET's own wait for its requests. It still goes once that ends, if the
    /// process lives on.
    /// </summary>
    void LogNotUnloaded(HostSlot[] waiting)
    {
        foreach (var slot in waiting)
        {
            if (slot.Unloaded.IsCompleted)
                continue;

            if (slot.SinceRetired is not { } since)
                Log.NotUnloadedNotBegun(VirtualPath, PhysicalPath, slot.Token, Options.ShutdownTimeout);
            else if (slot.Active is var active and > 0)
                Log.NotUnloadedCalls(VirtualPath, PhysicalPath, slot.Token, Options.ShutdownTimeout, Math.Round(since.TotalSeconds, 1), active);
            else
                Log.NotUnloadedWaiting(VirtualPath, PhysicalPath, slot.Token, Options.ShutdownTimeout, Math.Round(since.TotalSeconds, 1));
        }
    }

    /// <summary>
    /// What is left of <see cref="SystemWebApplicationOptions.ShutdownTimeout"/>, counted from the start of stopping. One over
    /// <see cref="int.MaxValue"/> milliseconds, longer than .NET can be asked to wait, is no limit.
    /// </summary>
    TimeSpan Remaining(Stopwatch stopwatch)
    {
        var timeout = Options.ShutdownTimeout;
        if (timeout == Timeout.InfiniteTimeSpan || timeout.TotalMilliseconds > int.MaxValue)
            return Timeout.InfiniteTimeSpan;

        var elapsed = stopwatch.Elapsed;
        return timeout > elapsed ? timeout - elapsed : TimeSpan.Zero;
    }

}
