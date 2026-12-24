using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// Watches whether .NET Framework's thread pool runs what is queued to it without delay, and logs when it doesn't. Once all
/// its threads are held, by pages that block on tasks say, what runs on it waits for it to add threads, one or two a second
/// at best: what follows an <c>await</c> in ASP.NET, the tasks pages start and, on a .NET Framework host, the server's own
/// work, and the pages of the applications on the thread pool. Nothing else would say so: on a .NET Framework host the
/// server's own warning comes from a timer on this pool, which waits like the rest, and on a .NET 10 host the host watches
/// .NET 10's pool, not this one.
/// </summary>
/// <remarks>
/// A thread of its own, in the default AppDomain, queues nothing to the pool once a second, and times how long that waits
/// for a thread. A thread of the pool could not: it would wait with what it watches.
/// </remarks>
static class ThreadPoolProbe
{

    /// <summary>
    /// How long what is queued may wait for a thread, beyond which the pool is starved: two of the half seconds after which it
    /// adds a thread.
    /// </summary>
    static readonly TimeSpan Threshold = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long the probe waits between one look and the next.
    /// </summary>
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    static readonly OncePerMinute starved = new OncePerMinute();
    static readonly ManualResetEvent ran = new ManualResetEvent(false);
    static readonly WaitCallback run = _ => ran.Set();
    static int started;

    /// <summary>
    /// Starts watching, once a process. Throws nothing: the host runs without it if it can't.
    /// </summary>
    public static void Start()
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            return;

        try
        {
            new Thread(Watch) { IsBackground = true, Name = ".NET Framework thread pool probe" }.Start();
        }
        catch (Exception e)
        {
            HostCallbacks.TryLog(HostCallbacks.Warning, LogEvents.ProbeNotStarted, 0, "Nothing watches whether the .NET Framework thread pool runs what is queued to it without delay.", e);
        }
    }

    /// <summary>
    /// Looks once a second for as long as the process runs. What fails in a look, an interrupt by an application that
    /// interrupts threads it doesn't own say, leaves the next to try again; an abort ends the thread, which ends nothing
    /// else.
    /// </summary>
    static void Watch()
    {
        while (true)
        {
            try
            {
                Look();
            }
            catch
            {
                // it watches on
            }
        }
    }

    /// <summary>
    /// Queues nothing to the pool and waits for it to run, saying so if that takes long: once that it does, while it lasts,
    /// at most once a minute, and then how long it took.
    /// </summary>
    static void Look()
    {
        Thread.Sleep(Interval);
        ran.Reset();
        var queued = Stopwatch.GetTimestamp();
        ThreadPool.UnsafeQueueUserWorkItem(run, null);
        if (ran.WaitOne(Threshold))
            return;

        var told = starved.IsDue(out var skipped);
        if (told)
            LogStarved(skipped);

        ran.WaitOne();
        if (told)
            Log(HostCallbacks.Information, LogEvents.ThreadPoolRan, string.Format(CultureInfo.InvariantCulture, "What was queued to the .NET Framework thread pool ran after {0:0.0} s.", (Stopwatch.GetTimestamp() - queued) / (double)Stopwatch.Frequency));
    }

    /// <summary>
    /// Logs that what is queued waits: how the pool stands, how many calls into ASP.NET run, and what raises how many threads
    /// it starts without delay, which with an application's requests on the pool is that application's option. Throws nothing.
    /// </summary>
    static void LogStarved(int skipped)
    {
        try
        {
            ThreadPool.GetMinThreads(out var minimum, out _);
            ThreadPool.GetMaxThreads(out var maximum, out _);
            ThreadPool.GetAvailableThreads(out var available, out _);
            var calls = HostCallbacks.CallsInside();
            var onPool = ThreadPoolLimits.RunsRequests;
            var text = string.Format(CultureInfo.InvariantCulture, "What is queued to the .NET Framework thread pool has waited over a second for a thread: {0} of its threads are busy, of the {1} it may have, and beyond the {2} it starts without delay it adds one or two a second at best. What runs on it waits meanwhile: what follows an await in ASP.NET, the tasks pages start{3} and, on a .NET Framework host, the server's own work.", maximum - available, maximum, minimum, onPool ? ", the pages of the applications on the thread pool" : "");
            if (calls >= 0)
                text += string.Format(CultureInfo.InvariantCulture, " {0} calls into ASP.NET run now, whichever application's.", calls);

            text += onPool
                ? " Do pages block, on a task's Result say, or wait for something slow? Raise MinPoolThreads, in the options of an application on the thread pool, above the most pages that block at once; a busy processor slows the pool too."
                : " Do pages block, on a task's Result say? Raising how many threads the pool starts without delay, with ThreadPool.SetMinThreads in Application_Start, lets more of them run at once; a busy processor slows the pool too.";
            HostCallbacks.Log(HostCallbacks.Warning, LogEvents.ThreadPoolWaits, 0, text + OncePerMinute.Since(skipped));
        }
        catch
        {

        }
    }

    static void Log(int level, int eventId, string message)
    {
        try
        {
            HostCallbacks.Log(level, eventId, 0, message);
        }
        catch
        {

        }
    }

}
