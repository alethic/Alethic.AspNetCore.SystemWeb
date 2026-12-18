using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// An external application that recycles without a gap. When ASP.NET has decided to unload its AppDomain, that one
/// serves on while another starts, on the files as they are by then, and warms up; then the new one takes over, and the old
/// one unloads once its requests have finished. A new one that doesn't start, or answers a warm-up request with an error,
/// never serves: the old one goes on, and another attempt follows. The old one goes first only if the application is to be
/// offline, or if creating the new one takes so long that it may be waiting for the old.
/// </summary>
sealed class OverlappedApplication : ExternalApplication
{

    /// <summary>
    /// How long after ASP.NET's decision a new AppDomain is created, and after one that a change undid: what changes a
    /// file mostly changes others along with it, and each change costs the AppDomain that is starting by then.
    /// </summary>
    static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The longest time between attempts. The first follows a failed one after
    /// <see cref="SystemWebApplication.RetryDelay"/>, and each after that takes twice as long.
    /// </summary>
    static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long an AppDomain serves at least, from when it took over, unless something undoes it at once, over and over: what
    /// the last one changes as it ends, say, which is after the new one has begun to watch the files. So after
    /// <see cref="ExternalApplication.MaxAbandoned"/> in a row that ASP.NET was to unload sooner, the next come as after
    /// failed attempts, ever later.
    /// </summary>
    static readonly TimeSpan Settled = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long creating a new AppDomain, or warming it up, may take before the log says it isn't done.
    /// </summary>
    static readonly TimeSpan Slow = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How often a wait looks at what would end it.
    /// </summary>
    static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    readonly WarmUp warmUp;

    // since ASP.NET began to create the AppDomain that is to take over; null while that waits its turn
    volatile Stopwatch? creating;

    // since the serving AppDomain took over, written before it does; null for one that a request or the start had created.
    // And how many in a row had not settled, for the serving one's OnLeaving alone
    Stopwatch? sinceTakeover;
    int unsettled;

    public OverlappedApplication(string virtualPath, SystemWebApplicationOptions options, ILogger logger) :
        base(virtualPath, options, logger)
    {
        warmUp = new WarmUp(this, options.WarmUpUrls, logger);
    }

    /// <summary>
    /// Whether the application is to be offline. ASP.NET looks for the file at an AppDomain's first request, so only a new
    /// one answers with it; and one has to, rather than warm up beside the old.
    /// </summary>
    bool IsOffline => File.Exists(PhysicalPath + "App_Offline.htm");

    /// <summary>
    /// Has the AppDomain serve on if it does now and can, and a thread of its own see to the one that takes over.
    /// </summary>
    protected override bool OnLeaving(HostSlot slot, bool canServe)
    {
        if (!MarkLeaving(slot) || !canServe)
            return false;

        if (IsOffline)
        {
            LogOffline();
            return false;
        }

        unsettled = sinceTakeover != null && sinceTakeover.Elapsed < Settled ? unsettled + 1 : 0;
        var inARow = unsettled;
        new Thread(() => Replace(slot, inARow)) { IsBackground = true, Name = $"Recycling {VirtualPath}" }.Start();
        return true;
    }

    /// <summary>
    /// Creates AppDomains until one takes over from the one serving, or that one is no longer to serve. Throws nothing, as
    /// it runs on a thread of its own, which an exception would end the process from.
    /// </summary>
    /// <param name="old">The AppDomain that serves.</param>
    /// <param name="unsettled">How many in a row, with that one, ASP.NET was to unload soon after they had taken over.</param>
    void Replace(HostSlot old, int unsettled)
    {
        var delay = SettleDelay;
        if (unsettled >= MaxAbandoned)
        {
            delay = DelayAfter(unsettled - MaxAbandoned);
            TryLogUnsettled(unsettled, delay);
        }

        var failed = 0;
        var undone = 0;
        while (true)
        {
            try
            {
                if (!WaitBeside(old, delay) || TryReplace(old))
                    return;

                delay = SettleDelay;
                if (++undone < MaxAbandoned)
                    continue;

                throw new InvalidOperationException($"{undone} in a row began to unload as they came up. Does the application's start-up change its bin, App_Code, App_Browsers or web.config, or unload its AppDomain?");
            }
            catch (Exception e)
            {
                undone = 0;
                delay = DelayAfter(failed++);
                TryLogFailure(e, old, delay);
            }
        }
    }

    /// <summary>
    /// How long the next attempt waits, after so many that each had waited longer than the one before.
    /// </summary>
    static TimeSpan DelayAfter(int attempts) => TimeSpan.FromTicks(Math.Min(RetryDelay.Ticks << Math.Min(attempts, 16), MaxRetryDelay.Ticks));

    void TryLogUnsettled(int unsettled, TimeSpan delay)
    {
        try
        {
            Logger.LogWarning("The application for {VirtualPath} at {PhysicalPath} recycles over and over: ASP.NET was to unload {Count} AppDomains in a row within {Settled} s of their taking over, so the next starts in {Seconds} s. Does the application's Application_End change its bin, App_Code, App_Browsers or web.config, or delete a folder?", VirtualPath, PhysicalPath, unsettled, Settled.TotalSeconds, delay.TotalSeconds);
        }
        catch
        {

        }
    }

    void TryLogFailure(Exception e, HostSlot old, TimeSpan delay)
    {
        try
        {
            if (IsServing(old))
                Logger.LogError(e, "A new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} could not take over, so the last one goes on serving, as it was; another attempt follows in {Seconds} s.", VirtualPath, PhysicalPath, delay.TotalSeconds);
            else
                Logger.LogError(e, "A new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} could not take over. The last one no longer serves, so the next request creates another.", VirtualPath, PhysicalPath);
        }
        catch
        {

        }
    }

    /// <summary>
    /// Waits, while the old AppDomain serves. Returns <c>false</c> once it doesn't: the application has stopped, or is to be
    /// offline.
    /// </summary>
    bool WaitBeside(HostSlot old, TimeSpan delay)
    {
        var stopwatch = Stopwatch.StartNew();
        while (ServesOn(old))
        {
            if (stopwatch.Elapsed >= delay)
                return true;

            Thread.Sleep(PollInterval);
        }

        return false;
    }

    /// <summary>
    /// Whether the old AppDomain still serves, having let it go if the application is to be offline.
    /// </summary>
    bool ServesOn(HostSlot old)
    {
        if (!IsServing(old))
            return false;

        if (!IsOffline)
            return true;

        LetGo(old);
        LogOffline();
        return false;
    }

    void LogOffline() => Logger.LogInformation("The application for {VirtualPath} at {PhysicalPath} is to be offline, so its ASP.NET AppDomain unloads before another is there.", VirtualPath, PhysicalPath);

    /// <summary>
    /// Creates an AppDomain, warms it up, and has it take over. Returns <c>false</c> if it didn't through no fault of its
    /// own: a change began to unload it too, or none is to take over any more. Throws if it doesn't work. Whichever is not
    /// to serve starts to unload.
    /// </summary>
    bool TryReplace(HostSlot old)
    {
        // should the old one go meanwhile, the requests that then find none wait for this one
        lock (CreateLock)
        {
            var stopwatch = Stopwatch.StartNew();
            var slot = CreateBeside(old);
            if (slot == null)
                return false;

            var serves = false;
            try
            {
                Track(slot);
                if (slot.InitializationFailed)
                    throw new InvalidOperationException("ASP.NET could not initialize the application. The log has the details.");

                // warm or not, when nothing else serves by now
                var alone = !IsServing(old);
                var warm = alone || IsWarm(slot, old);
                if (warm)
                    slot.TakeOver();

                sinceTakeover = Stopwatch.StartNew();
                serves = warm && TryServe(slot);
                if (serves && alone)
                    Logger.LogInformation("ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} created in {Elapsed} ms.", VirtualPath, PhysicalPath, stopwatch.ElapsedMilliseconds);
                else if (serves)
                    Logger.LogInformation("ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} created and warmed up in {Elapsed} ms; it takes over from the last, which unloads once its requests have finished.", VirtualPath, PhysicalPath, stopwatch.ElapsedMilliseconds);

                return serves;
            }
            finally
            {
                HostBridge.StopHost(serves ? old : slot);
            }
        }
    }

    /// <summary>
    /// <see cref="Create"/>, on a thread of its own, so that the old AppDomain can be let go before that returns. Start-up code
    /// of the application's runs meanwhile: waiting for something the old one holds, it would wait forever, and keep the
    /// process from creating any other AppDomain. Before that, it waits for those under way, with which the old one has
    /// nothing to do.
    /// </summary>
    HostSlot? CreateBeside(HostSlot old)
    {
        creating = null;
        var creation = Task.Factory.StartNew(() => Create(old), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var waiting = Stopwatch.StartNew();
        Stopwatch? slow = null;
        while (Task.WaitAny(new Task[] { creation }, PollInterval) != 0)
        {
            try
            {
                if (!ServesOn(old))
                    continue;

                var since = creating ?? waiting;
                if (since != waiting && since.Elapsed >= Options.OverlapTimeout)
                {
                    LetGo(old);
                    Logger.LogWarning("The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still being created after {Seconds} s, so the last one unloads, as it may hold what the new one waits for. Requests wait until that is there.", VirtualPath, PhysicalPath, Options.OverlapTimeout.TotalSeconds);
                }
                else if (since != slow && since.Elapsed >= Slow)
                {
                    slow = since;
                    if (since == waiting)
                        Logger.LogWarning("The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} has waited {Seconds} s for its turn, and the last one serves until it is there: ASP.NET creates them one at a time, and is still at another application's.", VirtualPath, PhysicalPath, Slow.TotalSeconds);
                    else
                        Logger.LogWarning("The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still being created after {Seconds} s, and the last one serves until it is there, for {Limit} s at most. Does the application's start-up wait for something that one holds?", VirtualPath, PhysicalPath, Slow.TotalSeconds, Options.OverlapTimeout.TotalSeconds);
                }
            }
            catch
            {
                // a logger that throws: the AppDomain still comes, and is to be stopped if nothing else
            }
        }

        return creation.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Creates an AppDomain, waiting for that of an earlier attempt to leave ASP.NET's table. Returns <c>null</c> if it
    /// began to unload as it was created, or none is to take over any more.
    /// </summary>
    HostSlot? Create(HostSlot old)
    {
        var stopwatch = Stopwatch.StartNew();
        while (IsServing(old) && !IsOffline)
        {
            var slot = TryCreateHost(out var letGo, () =>
            {
                // on the files as they are now, not as they were when this one's turn was still to come
                creating = Stopwatch.StartNew();
                old.PrepareNext();
            });

            if (slot != null || letGo)
                return slot;

            if (stopwatch.Elapsed >= PreviousTimeout)
                throw new InvalidOperationException($"An earlier one is still registered under app ID {AppId}.");

            Thread.Sleep(PreviousPoll);
        }

        return null;
    }

    /// <summary>
    /// Has a new AppDomain answer the warm-up requests, and returns whether it can take over: not if a change has begun to
    /// unload it meanwhile, or none is to take over any more, which it doesn't wait out the requests for. Throws if it
    /// answers one with an error. However long they take, the old one serves: unlike a creation, they keep nobody else
    /// waiting.
    /// </summary>
    bool IsWarm(HostSlot slot, HostSlot old)
    {
        if (!CanTakeOver(slot, old))
            return false;

        // ASP.NET runs a request on the thread that brings it
        var requests = Task.Run(() => warmUp.RunAsync(slot));
        var stopwatch = Stopwatch.StartNew();
        var slow = false;
        while (true)
        {
            var done = Task.WaitAny(new Task[] { requests }, PollInterval) == 0;
            if (!CanTakeOver(slot, old))
                return false;

            if (done)
                break;

            if (!slow && stopwatch.Elapsed >= Slow)
            {
                slow = true;
                try
                {
                    Logger.LogWarning("The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still warming up after {Seconds} s, and the last one serves until it has. Does it wait for something that one holds?", VirtualPath, PhysicalPath, Slow.TotalSeconds);
                }
                catch
                {
                    // a logger that throws: what the AppDomain answers decides, and nothing else
                }
            }
        }

        var failure = requests.GetAwaiter().GetResult();
        return failure == null ? true : throw new InvalidOperationException(failure);
    }

    /// <summary>
    /// Whether a new AppDomain may still take over from the old: ASP.NET has not decided to unload it too, for a change made
    /// since, though it may yet wait for others to follow; and the old one is to have a successor.
    /// </summary>
    bool CanTakeOver(HostSlot slot, HostSlot old) => !slot.IsLeaving && !slot.IsGoing() && IsServing(old) && !IsOffline;

}
