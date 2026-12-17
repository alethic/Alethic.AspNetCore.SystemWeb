using System;
using System.Threading;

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
/// pool has room for another.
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

    /// <summary>
    /// One more of the pool's threads waits for a client, or one less.
    /// </summary>
    public static void OnWaiting(int change)
    {
        lock (limitsLock)
        {
            waiting += change;
            Read();
            Set();
        }
    }

    /// <summary>
    /// Runs <paramref name="start"/>, with which ASP.NET comes up in an AppDomain, and keeps how many threads the pool starts
    /// without delay. ASP.NET sets that to one per processor then; but an application may have raised it, or a host on .NET
    /// Framework.
    /// </summary>
    public static int KeepMinimum(Func<int> start)
    {
        int kept;
        lock (limitsLock)
        {
            Read();
            kept = minimum;
        }

        ThreadPool.GetMinThreads(out _, out var ports);
        try
        {
            return start();
        }
        finally
        {
            lock (limitsLock)
            {
                ThreadPool.GetMinThreads(out var threads, out var portsNow);
                if (portsNow < ports)
                    ThreadPool.SetMinThreads(threads, ports);

                Read();
                minimum = Math.Max(minimum, kept);
                Set();
            }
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

    static void Set()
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
    }

}
