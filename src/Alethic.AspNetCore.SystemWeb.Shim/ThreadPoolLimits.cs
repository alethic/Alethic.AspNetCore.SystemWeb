using System;
using System.Threading;

using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// The limits of .NET Framework's thread pool, of which a process has one, whatever its AppDomains: so this is in the
/// default AppDomain. Others set them too, ASP.NET each time it comes up in an AppDomain, and the host or an application if
/// it likes: what is found to have changed is theirs, and what is done here comes on top.
/// </summary>
/// <remarks>
/// What follows an <c>await</c> runs on this pool, and waits there for a client that sends or takes slowly, unless it does
/// that asynchronously too. The pool starts with a thread per processor, and once they are all in use adds one or two a
/// second at best. So a few such clients would hold up all the others, and on .NET Framework, where the server has its
/// threads from the same pool, the server with them, which then can't even read what they wait for. So for each thread that
/// waits the pool has room for another. What is logged of it is logged once the lock is released, as the host's logger may
/// take its time.
///
/// Once an application's requests run on this pool, with <c>SystemWebThreads.ThreadPool</c> on a .NET Framework host, the pool
/// keeps the most threads it may have apart from ASP.NET too. ASP.NET sets that to 100 per processor as it comes up, and pages
/// that block, as many as the host lets in, could take them all: then nothing would run on the pool again, the server and
/// whatever the pages wait for included. And it starts at least as many threads without delay as the applications on it ask
/// for with <c>MinPoolThreads</c>, the most of them, as the host has it each time ASP.NET has come up, with the room for
/// threads that wait on top: so what ASP.NET lowers is put back to that at least as it comes up, and an application that sets
/// less has that only until the limits are next set here. No maximum is raised for it: a pool whose maximum is lower starts
/// as many as it may have.
/// </remarks>
static class ThreadPoolLimits
{

    /// <summary>
    /// How many threads the pool may have on top of its own limits: as many as ASP.NET lets it have in all.
    /// </summary>
    static readonly int MostWaiting = 100 * Environment.ProcessorCount;

    /// <summary>
    /// The most threads the pool can have. It takes a higher maximum without a word, and has this.
    /// </summary>
    const int MaxPossible = short.MaxValue;

    // guards the fields below it
    static readonly object limitsLock = new object();
    static int waiting;

    // the limits, without the threads that wait
    static int minimum;
    static int maximum;

    // the most as another than ASP.NET has set it, or the pool had it to begin with; which it has again, for as long as the
    // process runs, once an application's requests run on the pool. And how many times ASP.NET is coming up, as whatever is
    // found to have changed meanwhile is ASP.NET's
    static int outsideMaximum;
    static bool keepsMaximum;
    static int starting;

    // how many threads the host's applications on the pool ask it to start without delay, the most of them, as the host said
    // when ASP.NET last came up: once an application's requests run on it, the pool starts no fewer, as far as its maximum
    // lets it
    static int floor;

    // and with them: what the pool had when this last looked, or set them
    static int currentMinimum;
    static int currentMaximum;

    // whether the pool's limits have been logged, as they are once ASP.NET has first come up; and whether it has been that the
    // pool keeps a lower minimum than it is to have: its own, or on a .NET Framework host the applications' MinPoolThreads if
    // that is more, and the threads that wait. A pool that does goes on doing so for as long as the process runs
    static int limitsLogged;
    static int refusalLogged;

    // more threads wait than the pool is given room for, which may come again and again
    static readonly OncePerMinute tooMany = new OncePerMinute();

    /// <summary>
    /// One more of the pool's threads waits for a client, or one less.
    /// </summary>
    public static void OnWaiting(int change)
    {
        int wanted, kept, now;
        lock (limitsLock)
        {
            waiting += change;
            Read();
            wanted = Set(out kept);
            now = waiting;
        }

        // as the one comes that the pool has no room for, not with each one after it
        if (now > MostWaiting && now - change <= MostWaiting && tooMany.IsDue(out var skipped))
            LogTooMany(now, skipped);

        if (wanted != 0)
            LogRefused(wanted, kept);
    }

    /// <summary>
    /// Whether an application's requests run on the pool, as they do from the first AppDomain of one that runs them there on,
    /// for as long as the process runs.
    /// </summary>
    public static bool RunsRequests
    {
        get
        {
            lock (limitsLock)
                return keepsMaximum;
        }
    }

    /// <summary>
    /// Runs <paramref name="start"/>, with which ASP.NET comes up in an AppDomain, and keeps how many threads the pool
    /// starts without delay. ASP.NET sets that to one per processor then; but an application may have raised it, or a host
    /// on .NET Framework. And it sets the most threads the pool may have to 100 per processor, which the pool keeps apart
    /// from ASP.NET once an application's requests run on it, when it also starts no fewer threads without delay than the
    /// host's applications on the pool ask for, the most of them, as far as its maximum lets it, whichever application
    /// ASP.NET comes up for. Whatever sets them meanwhile counts as ASP.NET, the application's start-up code included. Logs
    /// the limits the pool has once ASP.NET has come up, at Information the first time and at Debug after that; and at
    /// Information what was lowered meanwhile and had to be put back.
    /// </summary>
    /// <param name="start">What has ASP.NET come up.</param>
    /// <param name="requestsOnPool">Whether the application's requests run on the pool, from now on.</param>
    /// <param name="token">The host token of what ASP.NET comes up for, in whose host's log the limits go.</param>
    /// <param name="virtualPath">The virtual path of the application ASP.NET comes up for, which the log names.</param>
    /// <param name="physicalPath">And its physical path.</param>
    public static int Keep(Func<int> start, bool requestsOnPool, long token, string virtualPath, string physicalPath)
    {
        int kept;
        lock (limitsLock)
        {
            Read();
            kept = minimum;
            keepsMaximum |= requestsOnPool;
            starting++;
        }

        ThreadPool.GetMinThreads(out _, out var ports);
        var up = false;
        try
        {
            var result = start();
            up = true;
            return result;
        }
        finally
        {
            int lowered, loweredPorts, loweredMost, wanted, pinned;
            lock (limitsLock)
            {
                ThreadPool.GetMinThreads(out var threads, out var portsNow);
                loweredPorts = portsNow < ports ? portsNow : 0;
                if (portsNow < ports)
                    ThreadPool.SetMinThreads(threads, ports);

                Read();
                starting--;
                lowered = minimum < kept ? minimum : 0;
                loweredMost = keepsMaximum && maximum < outsideMaximum ? maximum : 0;
                minimum = Math.Max(minimum, kept);

                // as the minimum, so that only another lowering counts the next time
                if (keepsMaximum)
                    maximum = Math.Max(maximum, outsideMaximum);

                // what the host has now, read under the lock: one read before it could be older, and lower, than what an
                // AppDomain created meanwhile put in, for another host that has since mapped an application asking for more
                var asked = HostCallbacks.MinPoolThreads();
                if (asked >= 0)
                    floor = asked;

                wanted = Set(out pinned);
            }

            if (up)
                LogLimits(lowered, loweredPorts, loweredMost, token, virtualPath, physicalPath);

            if (wanted != 0)
                LogRefused(wanted, pinned);
        }
    }

    static void Read()
    {
        ThreadPool.GetMinThreads(out var min, out _);
        ThreadPool.GetMaxThreads(out var max, out _);
        if (min != currentMinimum)
            minimum = currentMinimum = min;
        if (max != currentMaximum)
        {
            maximum = currentMaximum = max;
            if (starting == 0)
                outsideMaximum = max;
        }
    }

    /// <summary>
    /// Gives the pool its limits, with room for the threads that wait, and, once an application's requests run on it, the
    /// minimum the applications on it ask for under its own. Asks for no higher a minimum than the maximum, which the pool
    /// would refuse whole, the minimum for I/O with it: so with a lower maximum the pool starts as many threads as it may have.
    /// Returns the minimum it is to have if it keeps a lower one, which <paramref name="kept"/> then is; 0 if it has that. A
    /// pool says when it refuses a minimum, but one forced on it, by <c>ThreadPool_ForceMinWorkerThreads</c>, it keeps without
    /// a word: only reading it back tells.
    /// </summary>
    static int Set(out int kept)
    {
        ThreadPool.GetMinThreads(out _, out var minIo);
        ThreadPool.GetMaxThreads(out _, out var maxIo);
        var more = Math.Min(waiting, MostWaiting);
        var most = Math.Min((keepsMaximum ? Math.Max(maximum, outsideMaximum) : maximum) + more, MaxPossible);
        var wanted = Math.Min((keepsMaximum ? Math.Max(minimum, floor) : minimum) + more, MaxPossible);
        var least = Math.Min(wanted, most);

        // in this order, as the pool refuses a minimum above its maximum
        if (most > currentMaximum && ThreadPool.SetMaxThreads(most, maxIo))
            currentMaximum = most;
        if (least != currentMinimum && ThreadPool.SetMinThreads(least, minIo))
            currentMinimum = least;
        if (most < currentMaximum && ThreadPool.SetMaxThreads(most, maxIo))
            currentMaximum = most;

        ThreadPool.GetMinThreads(out kept, out _);
        return kept < wanted ? wanted : 0;
    }

    /// <summary>
    /// Logs the limits the pool has once ASP.NET has come up for an application, and what it had to have put back of them.
    /// Throws nothing.
    /// </summary>
    static void LogLimits(int lowered, int loweredPorts, int loweredMost, long token, string virtualPath, string physicalPath)
    {
        try
        {
            ThreadPool.GetMinThreads(out var min, out var minIo);
            ThreadPool.GetMaxThreads(out var max, out var maxIo);
            if (lowered != 0 || loweredPorts != 0)
            {
                var to = lowered == 0 ? $"{loweredPorts} for I/O" : loweredPorts == 0 ? $"{lowered} worker threads" : $"{lowered} worker threads and {loweredPorts} for I/O";
                HostCallbacks.Log(HostCallbacks.Information, LogEvents.MinimumPutBack, token, $"ASP.NET lowered how many threads the .NET Framework thread pool starts without delay to {to} as it came up for {virtualPath} at {physicalPath}; it is back at {min} worker threads and {minIo} for I/O.");
            }

            if (loweredMost != 0)
                HostCallbacks.Log(HostCallbacks.Information, LogEvents.MaximumPutBack, token, $"As ASP.NET came up for {virtualPath} at {physicalPath}, the .NET Framework thread pool's maximum went down to {loweredMost} worker threads; it may have {max} again, as an application's requests run on the pool.");

            var first = Interlocked.Exchange(ref limitsLogged, 1) == 0;
            HostCallbacks.Log(first ? HostCallbacks.Information : HostCallbacks.Debug, LogEvents.ThreadPoolLimits, token, $"The .NET Framework thread pool starts {min} worker threads and {minIo} for I/O without delay, and has at most {max} and {maxIo}, as it stands once ASP.NET has come up for {virtualPath} at {physicalPath}.");
        }
        catch
        {

        }
    }

    /// <summary>
    /// Logs, once a process, that the pool keeps a lower minimum than it is to have: its own, or on a .NET Framework host the
    /// applications' <c>MinPoolThreads</c> if that is more, and the threads that wait for their clients. Throws nothing.
    /// </summary>
    static void LogRefused(int wanted, int kept)
    {
        try
        {
            if (Volatile.Read(ref refusalLogged) != 0 || Interlocked.Exchange(ref refusalLogged, 1) != 0)
                return;

            ThreadPool.GetMaxThreads(out var max, out _);
            HostCallbacks.Log(HostCallbacks.Warning, LogEvents.MinimumKeptLower, 0, $"The .NET Framework thread pool keeps its minimum at {kept} worker threads, not the {wanted} that it is to have, its maximum being {max}. It is to have its own minimum, or on a .NET Framework host the applications' MinPoolThreads if that is more, and the threads that wait for their clients. A minimum forced on the pool keeps it lower, by ThreadPool_ForceMinWorkerThreads say, or a maximum that can't be raised, or that the library doesn't raise for the MinPoolThreads of an application on the thread pool. Should more threads wait for their clients, or more pages block, than that minimum starts threads for, what else runs on the pool waits, on a .NET Framework host the server's own work too: for the pool to add threads, one or two a second at best, or, once it has as many as it may have, for one of them to come free.");
        }
        catch
        {

        }
    }

    /// <summary>
    /// Logs that more of the pool's threads wait for their clients than it is given room for. Throws nothing.
    /// </summary>
    static void LogTooMany(int waiting, int skipped)
    {
        try
        {
            HostCallbacks.Log(HostCallbacks.Warning, LogEvents.TooManyWaiting, 0, $"{waiting} of the .NET Framework thread pool's threads wait for their clients at once, more than the {MostWaiting} the pool is given room for: what runs on the pool next waits for it to add threads, one or two a second at best, on a .NET Framework host the server's own work too. Are many clients slow, or gone without closing?{OncePerMinute.Since(skipped)}");
        }
        catch
        {

        }
    }

}
