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
/// second. So a few such clients would hold up all the others, and on .NET Framework, where the server has its threads from
/// the same pool, the server with them, which then can't even read what they wait for. So for each thread that waits the
/// pool has room for another. What is logged of it is logged once the lock is released, as the host's logger may take its
/// time.
/// </remarks>
static class ThreadPoolLimits
{

    /// <summary>
    /// How many threads the pool may have on top of its own limits: as many as ASP.NET lets it have in all.
    /// </summary>
    static readonly int MostWaiting = 100 * Environment.ProcessorCount;

    // guards the fields below it
    static readonly object limitsLock = new object();
    static int waiting;

    // the limits, without the threads that wait
    static int minimum;
    static int maximum;

    // and with them: what the pool had when this last looked, or set them
    static int currentMinimum;
    static int currentMaximum;

    // whether the pool's limits have been logged, as they are once ASP.NET has first come up; and whether it has been that the
    // pool keeps a lower minimum than it is asked for, which is so for as long as the process runs once it is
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
    /// Runs <paramref name="start"/>, with which ASP.NET comes up in an AppDomain, and keeps how many threads the pool starts
    /// without delay. ASP.NET sets that to one per processor then; but an application may have raised it, or a host on .NET
    /// Framework. Logs the limits the pool has once ASP.NET has come up, at Information the first time and at Debug after
    /// that; and at Information what ASP.NET lowered that had to be put back.
    /// </summary>
    /// <param name="start">What has ASP.NET come up.</param>
    /// <param name="token">The host token of what ASP.NET comes up for, in whose host's log the limits go.</param>
    /// <param name="virtualPath">The virtual path of the application ASP.NET comes up for, which the log names.</param>
    /// <param name="physicalPath">And its physical path.</param>
    public static int KeepMinimum(Func<int> start, long token, string virtualPath, string physicalPath)
    {
        int kept;
        lock (limitsLock)
        {
            Read();
            kept = minimum;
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
            int lowered, loweredPorts, wanted, pinned;
            lock (limitsLock)
            {
                ThreadPool.GetMinThreads(out var threads, out var portsNow);
                loweredPorts = portsNow < ports ? portsNow : 0;
                if (portsNow < ports)
                    ThreadPool.SetMinThreads(threads, ports);

                Read();
                lowered = minimum < kept ? minimum : 0;
                minimum = Math.Max(minimum, kept);
                wanted = Set(out pinned);
            }

            if (up)
                LogLimits(lowered, loweredPorts, token, virtualPath, physicalPath);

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
            maximum = currentMaximum = max;
    }

    /// <summary>
    /// Gives the pool its limits, with room for the threads that wait. Returns the minimum asked for if the pool keeps a lower
    /// one, which <paramref name="kept"/> then is; 0 if it has what was asked for. A pool says when it refuses a minimum, but
    /// one forced on it, by <c>ThreadPool_ForceMinWorkerThreads</c>, it keeps without a word: only reading it back tells.
    /// </summary>
    static int Set(out int kept)
    {
        ThreadPool.GetMinThreads(out _, out var minIo);
        ThreadPool.GetMaxThreads(out _, out var maxIo);
        var more = Math.Min(waiting, MostWaiting);

        // in this order, as the pool refuses a minimum above its maximum
        if (maximum + more > currentMaximum && ThreadPool.SetMaxThreads(maximum + more, maxIo))
            currentMaximum = maximum + more;
        if (minimum + more != currentMinimum && ThreadPool.SetMinThreads(minimum + more, minIo))
            currentMinimum = minimum + more;
        if (maximum + more < currentMaximum && ThreadPool.SetMaxThreads(maximum + more, maxIo))
            currentMaximum = maximum + more;

        ThreadPool.GetMinThreads(out kept, out _);
        return kept < minimum + more ? minimum + more : 0;
    }

    /// <summary>
    /// Logs the limits the pool has once ASP.NET has come up for an application, and what it had to have put back of them.
    /// Throws nothing.
    /// </summary>
    static void LogLimits(int lowered, int loweredPorts, long token, string virtualPath, string physicalPath)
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

            var first = Interlocked.Exchange(ref limitsLogged, 1) == 0;
            HostCallbacks.Log(first ? HostCallbacks.Information : HostCallbacks.Debug, LogEvents.ThreadPoolLimits, token, $"The .NET Framework thread pool starts {min} worker threads and {minIo} for I/O without delay, and has at most {max} and {maxIo}, as it stands once ASP.NET has come up for {virtualPath} at {physicalPath}.");
        }
        catch
        {

        }
    }

    /// <summary>
    /// Logs, once a process, that the pool keeps a lower minimum than it is asked for. Throws nothing.
    /// </summary>
    static void LogRefused(int wanted, int kept)
    {
        try
        {
            if (Volatile.Read(ref refusalLogged) != 0 || Interlocked.Exchange(ref refusalLogged, 1) != 0)
                return;

            ThreadPool.GetMaxThreads(out var max, out _);
            HostCallbacks.Log(HostCallbacks.Warning, LogEvents.MinimumKeptLower, 0, $"The .NET Framework thread pool keeps its minimum at {kept} worker threads, though the library asked for {wanted}, its maximum being {max}: a minimum forced on the pool does that, by ThreadPool_ForceMinWorkerThreads say, or a maximum that can't be raised. The library can then make no room beyond that minimum for threads that wait for their clients: should more wait, what else runs on the pool waits for it to add threads, one or two a second, on a .NET Framework host the server's own work too.");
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
            HostCallbacks.Log(HostCallbacks.Warning, LogEvents.TooManyWaiting, 0, $"{waiting} of the .NET Framework thread pool's threads wait for their clients at once, more than the {MostWaiting} the pool is given room for: what runs on the pool next waits for it to add threads, one or two a second, on a .NET Framework host the server's own work too. Are many clients slow, or gone without closing?{OncePerMinute.Since(skipped)}");
        }
        catch
        {

        }
    }

}
