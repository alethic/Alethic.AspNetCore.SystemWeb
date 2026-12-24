#if NET

using System;
using System.Diagnostics;
using System.Threading;

using Alethic.AspNetCore.SystemWeb.Interop;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// Watches whether .NET 10's thread pool runs what is queued to it without delay, once an application's requests run on it,
/// and logs when it doesn't. Once all its threads are held, by pages that block say, what runs on it waits for it to add
/// threads, one or two a second at best: the server's own work, and the pages. Nothing else would say so: the .NET Framework
/// side watches .NET Framework's pool, not this one.
/// </summary>
/// <remarks>
/// A thread of its own queues nothing to the pool once a second, and times how long that waits for a thread. A thread of the
/// pool could not: it would wait with what it watches. What it logs goes to the host that started last, as the pool is the
/// process's.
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

    /// <summary>
    /// How long after it has said that the pool waits the probe says so again, at the soonest.
    /// </summary>
    static readonly TimeSpan Quiet = TimeSpan.FromMinutes(1);

    static readonly ManualResetEventSlim ran = new ManualResetEventSlim(false);
    static readonly WaitCallback run = _ => ran.Set();
    static int started;

    // the probe's thread's alone: since when it last said that the pool waits, and how many times it found it so since then
    static Stopwatch? sinceTold;
    static int untold;

    /// <summary>
    /// Starts watching, once a process. Throws nothing: the host runs without it if it can't.
    /// </summary>
    public static void Start()
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            return;

        try
        {
            // in no context of the mapping's
            new Thread(Watch) { IsBackground = true, Name = ".NET 10 thread pool probe" }.UnsafeStart();
        }
        catch (Exception e)
        {
            HostBridge.Logs?.Threads.ProbeNotStarted(e);
        }
    }

    /// <summary>
    /// Looks once a second for as long as the process runs. What fails in a look leaves the next to try again.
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
        if (ran.Wait(Threshold))
            return;

        var told = sinceTold == null || sinceTold.Elapsed >= Quiet;
        if (told)
        {
            ThreadPool.GetMinThreads(out var minimum, out _);
            ThreadPool.GetMaxThreads(out var maximum, out _);
            HostBridge.Logs?.Threads.PoolWaits(ThreadPool.ThreadCount, ThreadPool.PendingWorkItemCount, minimum, maximum, HostBridge.ActiveCalls, untold);
            sinceTold = Stopwatch.StartNew();
            untold = 0;
        }
        else
        {
            untold++;
        }

        ran.Wait();
        if (told)
            HostBridge.Logs?.Threads.PoolRan(Math.Round(Stopwatch.GetElapsedTime(queued).TotalSeconds, 1));
    }

}

#endif
