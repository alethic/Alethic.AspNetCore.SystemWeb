using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Remoting;
using System.Threading;

using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// Watches whether .NET Framework's thread pool runs what is queued to it without delay, and logs when it doesn't. Once all
/// its threads are held, by pages that block on tasks say, what runs on it waits for it to add threads, one or two a second
/// at best: what follows an <c>await</c> in ASP.NET, the tasks pages start, timers and, on a .NET Framework host, the
/// server's own work, and the pages of the applications on the thread pool. Nothing else would say so: on a .NET Framework
/// host the server's own warning comes from a timer on this pool, which waits like the rest, and on a .NET 10 host the host
/// watches .NET 10's pool, not this one.
/// </summary>
/// <remarks>
/// The pool keeps a queue for each AppDomain, and serves the queues in turn: what an AppDomain queues waits behind what its
/// own queue holds, and for its turn, but never behind another AppDomain's work. So one thread of its own, in the default
/// AppDomain, watches one queue for each AppDomain: each ASP.NET AppDomain's, from when its <see cref="NativeHost"/> is
/// attached until it unloads, and on a .NET Framework host the default AppDomain's, where the server's own work waits. A
/// thread of the pool could not: it would wait with what it watches. Twice a second it looks at each queue: it queues
/// nothing to it, from inside its AppDomain, a second after what it queued there last ran, and times how long that waits for
/// a thread. It calls into an ASP.NET AppDomain by remoting, off the request path, as <see cref="NativeEntry"/> pings one: a
/// call into an AppDomain that has gone fails with an exception, where a call through a native pointer would end the process.
/// What it says of an ASP.NET AppDomain's queue goes to the log of that AppDomain's application, and what it says of the
/// default AppDomain's to the log of the host that last started an application.
/// </remarks>
static class ThreadPoolProbe
{

    /// <summary>
    /// How long what is queued may wait for a thread before the log says so: two seconds. The pool hands its threads to the
    /// queues in turn, and while the processors are less than 80% busy it adds one only once nothing has been taken from its
    /// queues for half a second, about one a second: so what is queued with nothing ahead of it may wait up to a second for
    /// its turn behind each AppDomain whose work holds threads, and with one such AppDomain this keeps a margin.
    /// </summary>
    static readonly long Threshold = 2 * Stopwatch.Frequency;

    /// <summary>
    /// How long what is queued has waited, at least, for its queue to count among those that a line says have waited too: a
    /// second, about one turn behind one AppDomain.
    /// </summary>
    static readonly long SlowAfter = Stopwatch.Frequency;

    /// <summary>
    /// How long after what was queued to a queue ran the probe queues the next: a second.
    /// </summary>
    static readonly long Gap = Stopwatch.Frequency;

    /// <summary>
    /// How long the probe waits between one look and the next.
    /// </summary>
    static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// What a line advises once the pool has every thread it may have, when a higher minimum would change nothing.
    /// </summary>
    const string AwaitRatherThanBlock = " The pool has every thread it may have, so what waits runs only as one comes free: have pages await rather than block.";

    static int started;

    // whether the probe's thread runs: from just before it starts, unless it fails to, until it ends, which nothing makes it do
    static int running;

    // whether the server's own work is queued to the pool in the default AppDomain, as on a .NET Framework host
    static bool serverOnFrameworkPool;

    // the queues of the AppDomains attached since the probe's last look, which it watches from then on
    static readonly ConcurrentQueue<Watched> added = new ConcurrentQueue<Watched>();

    // the probe's thread's alone: the queues it watches
    static readonly List<Watched> queues = new List<Watched>();

    /// <summary>
    /// Starts watching, once a process, the default AppDomain's queue too if the server's own work waits there. Throws
    /// nothing: the host runs without it if it can't.
    /// </summary>
    /// <param name="serverOnFrameworkPool">
    /// Whether the server's own work is queued to the pool in the default AppDomain, as on a .NET Framework host: the bridge
    /// table's <c>ServerOnFrameworkPool</c>.
    /// </param>
    public static void Start(bool serverOnFrameworkPool)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            return;

        try
        {
            ThreadPoolProbe.serverOnFrameworkPool = serverOnFrameworkPool;
            if (serverOnFrameworkPool)
                added.Enqueue(new Watched(0, null, false));

            // in no context: its calls into ASP.NET AppDomains carry nothing of its caller's, whose logical call context
            // remoting would serialize with each of them. .NET Framework gives the thread its caller's principal all the
            // same, which each look clears
            var thread = new Thread(Run) { IsBackground = true, Name = ".NET Framework thread pool probe" };
            Volatile.Write(ref running, 1);
            if (ExecutionContext.IsFlowSuppressed())
            {
                thread.Start();
            }
            else
            {
                using (ExecutionContext.SuppressFlow())
                    thread.Start();
            }
        }
        catch (Exception e)
        {
            Volatile.Write(ref running, 0);
            HostCallbacks.TryLog(HostCallbacks.Warning, LogEvents.ProbeNotStarted, 0, "Nothing watches whether the .NET Framework thread pool runs what is queued to it without delay.", e);
        }
    }

    /// <summary>
    /// Watches the queue of an ASP.NET AppDomain, from the probe's next look until the AppDomain unloads. Called once its
    /// <see cref="NativeHost"/> is attached, outside the lock that AppDomains are created under. Throws nothing, waits for
    /// nothing, and registers nothing unless the probe's thread runs.
    /// </summary>
    /// <param name="token">The AppDomain's host token, in whose host's log what is said of its queue goes.</param>
    /// <param name="host">Its <see cref="NativeHost"/>, a proxy, which the probe calls by remoting.</param>
    /// <param name="requestsOnPool">
    /// Whether the application's requests run on the pool, which its <c>MinPoolThreads</c> then sizes.
    /// </param>
    public static void Watch(long token, NativeHost host, bool requestsOnPool)
    {
        try
        {
            if (Volatile.Read(ref running) != 0)
                added.Enqueue(new Watched(token, host, requestsOnPool));
        }
        catch
        {
            // unwatched: the AppDomain serves all the same
        }
    }

    /// <summary>
    /// Looks twice a second for as long as the process runs. What fails in a look, an interrupt by an application that
    /// interrupts threads it doesn't own say, leaves the next to try again. An abort ends the thread, which ends nothing else:
    /// it says so, and no queue is registered from then on.
    /// </summary>
    static void Run()
    {
        try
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
        finally
        {
            Volatile.Write(ref running, 0);
            HostCallbacks.TryLog(HostCallbacks.Warning, LogEvents.ProbeNotStarted, 0, "Nothing watches whether the .NET Framework thread pool runs what is queued to it without delay.");
        }
    }

    /// <summary>
    /// Looks at each queue: says if what was queued to it has waited over <see cref="Threshold"/>, once while it does, at most
    /// once a minute for each queue, and then how long it waited; and queues the next, a second after the last ran. Waits for
    /// nothing that is queued.
    /// </summary>
    static void Look()
    {
        Thread.Sleep(Interval);

        // the thread's principal, which remoting would serialize with each call: .NET Framework gives a thread that of the
        // thread that starts it, however its context flows, and a host's logger may bind one by reading it as the probe
        // logs. So each look clears it first, and logs only once its calls are made
        Thread.CurrentPrincipal = null;

        while (added.TryDequeue(out var attached))
            queues.Add(attached);

        foreach (var queue in queues)
            queue.ReadName();

        // what has run, and what still waits. The clock is read for each queue before the queue is asked, so that 0 says that
        // nothing had run a moment after that time
        var waiting = new List<Watched>();
        var ran = new List<(Watched Queue, long Waited)>();
        for (var i = queues.Count - 1; i >= 0; i--)
        {
            var queue = queues[i];
            if (queue.Queued == 0)
                continue;

            var now = Stopwatch.GetTimestamp();
            long at;
            try
            {
                at = queue.Ran();
            }
            catch
            {
                // kept, though this look learns nothing of it
                continue;
            }

            if (at < 0)
            {
                queues.RemoveAt(i);
            }
            else if (at != 0)
            {
                // earlier than it was queued only if what an earlier call queued, though the call failed, ran meanwhile
                var waited = Math.Max(0, at - queue.Queued);
                queue.Slow = waited >= SlowAfter;
                if (queue.Told)
                    ran.Add((queue, waited));

                queue.Queued = 0;
                queue.LastRan = at;
                queue.Warned = false;
                queue.Told = false;
            }
            else
            {
                var waited = now - queue.Queued;
                if (waited >= SlowAfter)
                    queue.Slow = true;

                if (waited > Threshold && !queue.Warned)
                    waiting.Add(queue);
            }
        }

        // the next, a second or more after the last ran
        for (var i = queues.Count - 1; i >= 0; i--)
        {
            var queue = queues[i];
            if (queue.Queued != 0 || (queue.LastRan != 0 && Stopwatch.GetTimestamp() - queue.LastRan < Gap))
                continue;

            long queued;
            try
            {
                queued = queue.Queue();
            }
            catch
            {
                // nothing queued, as far as the probe knows: the next look tries again
                continue;
            }

            if (queued < 0)
                queues.RemoveAt(i);
            else
                queue.Queued = queued;
        }

        // said once while it waits, if the queue's minute allows, with how many of the others have waited a second or more
        // too, now that every queue has been read, and those found gone forgotten
        foreach (var queue in waiting)
        {
            queue.Warned = true;
            if (!queue.Waits.IsDue(out var skipped))
                continue;

            var slow = 0;
            foreach (var other in queues)
                if (other != queue && other.Slow)
                    slow++;

            LogWaits(queue, queues.Count - 1, slow, skipped);
            queue.Told = true;
        }

        foreach (var (queue, waited) in ran)
            LogRan(queue, waited);
    }

    /// <summary>
    /// Logs that what was queued to a queue has waited over <see cref="Threshold"/>: how the pool stands, how many calls into
    /// ASP.NET run, how many of the other queues have waited too, and what to do. That is to have pages await rather than
    /// block once the pool has every thread it may have, and otherwise to raise how many threads it starts without delay,
    /// which for an application's requests on the pool is that application's option. Throws nothing.
    /// </summary>
    /// <param name="queue">The queue.</param>
    /// <param name="others">How many other queues the probe watches.</param>
    /// <param name="slow">How many of them have waited a second or more too.</param>
    /// <param name="skipped">How many times it was not logged since it last was.</param>
    static void LogWaits(Watched queue, int others, int slow, int skipped)
    {
        try
        {
            ThreadPool.GetMinThreads(out var minimum, out _);
            ThreadPool.GetMaxThreads(out var maximum, out _);
            ThreadPool.GetAvailableThreads(out var available, out _);
            var figures = string.Format(CultureInfo.InvariantCulture, "{0} of its threads are busy, of the {1} it may have, and beyond the {2} it starts without delay it adds one or two a second at best.", maximum - available, maximum, minimum);
            var atMaximum = available <= 0;
            if (queue.Token == 0)
                HostCallbacks.Log(HostCallbacks.Warning, LogEvents.ThreadPoolWaits, 0, HostWaits(figures, atMaximum, others, slow) + OncePerMinute.Since(skipped));
            else
                HostCallbacks.Log(HostCallbacks.Warning, LogEvents.ThreadPoolWaitsInAppDomain, queue.Token, AppDomainWaits(queue, figures, atMaximum, others, slow) + OncePerMinute.Since(skipped));
        }
        catch
        {

        }
    }

    /// <summary>
    /// What the log says when what the host queues waits: the server's own work, and the pages of the applications on the
    /// thread pool.
    /// </summary>
    static string HostWaits(string figures, bool atMaximum, int others, int slow)
    {
        var calls = HostCallbacks.CallsInside();
        var onPool = ThreadPoolLimits.RunsRequests;
        var text = string.Format(CultureInfo.InvariantCulture, "What the host queues to the .NET Framework thread pool has waited over two seconds for a thread: {0} What waits meanwhile is the server's own work{1}.", figures, onPool ? ", and the pages of the applications on the thread pool" : "");
        if (calls >= 0)
            text += string.Format(CultureInfo.InvariantCulture, " {0} calls into ASP.NET run now, whichever application's.", calls);

        if (others > 0)
            text += string.Format(CultureInfo.InvariantCulture, " The pool serves the queue of each AppDomain in turn: of the ASP.NET AppDomains' queues watched, {1} of {0} have waited a second or more too{2}.", others, slow, slow > 0 ? "; their applications' logs say so once a wait passes two seconds, at most once a minute each" : "");

        if (atMaximum)
            return text + AwaitRatherThanBlock;

        return text + (onPool
            ? " Do pages block, on a task's Result say, or wait for something slow? Raise MinPoolThreads, in the options of an application on the thread pool, above the most pages that block at once; a busy processor slows the pool too."
            : " Do pages block, on a task's Result say? Raising how many threads the pool starts without delay, with ThreadPool.SetMinThreads in Application_Start, lets more of them run at once; a busy processor slows the pool too.");
    }

    /// <summary>
    /// What the log says when what an ASP.NET AppDomain queues waits: what follows an <c>await</c> in its pages, the tasks they
    /// start and its timers, and on a .NET Framework host the server's own work, which gets a thread only in its turn.
    /// </summary>
    static string AppDomainWaits(Watched queue, string figures, bool atMaximum, int others, int slow)
    {
        var calls = HostCallbacks.CallsInside(queue.Token);
        var all = HostCallbacks.CallsInside();
        var text = string.Format(CultureInfo.InvariantCulture, "What {0} queues to the .NET Framework thread pool has waited over two seconds for a thread: {1} What the application queues waits meanwhile: what follows an await in its pages, the tasks they start, its timers{2}.", queue.Name, figures, serverOnFrameworkPool ? "; and the server's own work gets a thread only in its turn" : "");

        // counted one after the other, as calls come and go: the calls into ASP.NET are never given as fewer than those into
        // this AppDomain, which are among them
        if (calls >= 0 && all >= 0)
            text += string.Format(CultureInfo.InvariantCulture, " {0} calls into this AppDomain run now, of {1} into ASP.NET.", calls, Math.Max(calls, all));

        if (others > 0)
            text += string.Format(CultureInfo.InvariantCulture, " The pool serves the queue of each AppDomain in turn: of the other queues watched{2}, {1} of {0} have waited a second or more too.", others, slow, serverOnFrameworkPool ? ", the host's among them" : "");

        if (atMaximum)
            return text + AwaitRatherThanBlock;

        return text + (queue.RequestsOnPool
            ? " Do its pages block, on a task's Result say, or wait for something slow? Raise this application's MinPoolThreads above the most pages that block at once; a busy processor slows the pool too."
            : " Do its pages block, on a task's Result say? ThreadPool.SetMinThreads in its Application_Start lets the pool start more threads without delay; a busy processor slows the pool too.");
    }

    /// <summary>
    /// Logs how long what was queued to a queue waited before it ran, once the log has said that it waits.
    /// </summary>
    static void LogRan(Watched queue, long waited)
    {
        var seconds = waited / (double)Stopwatch.Frequency;
        if (queue.Token == 0)
            Log(HostCallbacks.Information, LogEvents.ThreadPoolRan, 0, string.Format(CultureInfo.InvariantCulture, "What the host queued to the .NET Framework thread pool ran after {0:0.0} s.", seconds));
        else
            Log(HostCallbacks.Information, LogEvents.ThreadPoolRanInAppDomain, queue.Token, string.Format(CultureInfo.InvariantCulture, "What {0} queued to the .NET Framework thread pool ran after {1:0.0} s.", queue.Name, seconds));
    }

    static void Log(int level, int eventId, long token, string message)
    {
        try
        {
            HostCallbacks.Log(level, eventId, token, message);
        }
        catch
        {

        }
    }

    /// <summary>
    /// A queue the probe watches, and what it knows of it. Once registered, only the probe's thread touches it.
    /// </summary>
    sealed class Watched
    {

        // the queue's AppDomain's NativeHost, a proxy; or for the default AppDomain, the queue itself
        readonly NativeHost? host;
        readonly PoolQueue? local;

        // how the log names the AppDomain, once that could be read
        string? name;

        /// <summary>
        /// When what is queued now was queued, by the Stopwatch; 0 if nothing is.
        /// </summary>
        public long Queued;

        /// <summary>
        /// When what was queued last ran, by the Stopwatch; 0 if nothing has.
        /// </summary>
        public long LastRan;

        /// <summary>
        /// Whether what was queued has waited a second or more: set once what is queued now has, or what was queued last did,
        /// and cleared once what is queued runs within a second.
        /// </summary>
        public bool Slow;

        /// <summary>
        /// Whether what is queued now has waited over <see cref="Threshold"/>, by a look since it was queued.
        /// </summary>
        public bool Warned;

        /// <summary>
        /// Whether the log said so, and is to say how long it waited once it runs.
        /// </summary>
        public bool Told;

        /// <summary>
        /// Lets the log say that what is queued waits at most once a minute, for this queue.
        /// </summary>
        public readonly OncePerMinute Waits = new OncePerMinute();

        /// <param name="token">The host token of the queue's ASP.NET AppDomain; 0 for the default AppDomain's.</param>
        /// <param name="host">The AppDomain's <see cref="NativeHost"/>; <c>null</c> for the default AppDomain's.</param>
        /// <param name="requestsOnPool">Whether the application's requests run on the pool.</param>
        public Watched(long token, NativeHost? host, bool requestsOnPool)
        {
            Token = token;
            RequestsOnPool = requestsOnPool;
            this.host = host;
            if (host == null)
                local = new PoolQueue();
        }

        /// <summary>
        /// The host token of the queue's ASP.NET AppDomain, in whose host's log what is said of the queue goes; 0 for the
        /// default AppDomain's, which is the host's.
        /// </summary>
        public long Token { get; }

        /// <summary>
        /// Whether the application's requests run on the pool, which its <c>MinPoolThreads</c> then sizes.
        /// </summary>
        public bool RequestsOnPool { get; }

        /// <summary>
        /// The AppDomain as the log names it, by ASP.NET's name for it and its host token, once that could be read; by its
        /// host token until then.
        /// </summary>
        public string Name => name ?? $"ASP.NET AppDomain (host {Token})";

        /// <summary>
        /// Reads how the log names the AppDomain, unless that has been read: at the probe's first look at it, and if that
        /// fails, at the next. Throws nothing.
        /// </summary>
        public void ReadName()
        {
            if (name != null || host == null)
                return;

            try
            {
                name = host.Name;
            }
            catch
            {
                // the next look tries again
            }
        }

        /// <summary>
        /// Queues nothing to the pool, into the queue, from inside its AppDomain: returns when it did, by the Stopwatch; or -1,
        /// having queued nothing, if the AppDomain is unloading or has unloaded. Throws if the call fails otherwise.
        /// </summary>
        public long Queue()
        {
            if (local != null)
                return local.Queue();

            try
            {
                return host!.QueueInPool();
            }
            catch (Exception e) when (IsGone(e))
            {
                return -1;
            }
        }

        /// <summary>
        /// When what was queued last ran, by the Stopwatch: 0 if it has not yet; or -1 if the AppDomain is unloading or has
        /// unloaded. Throws if the call fails otherwise.
        /// </summary>
        public long Ran()
        {
            if (local != null)
                return local.Ran;

            try
            {
                return host!.RanInPool();
            }
            catch (Exception e) when (IsGone(e))
            {
                return -1;
            }
        }

        /// <summary>
        /// Whether a call failed as the AppDomain has unloaded, or as its unloading aborted the call inside it, which comes out
        /// of the call as the AppDomain's unloading.
        /// </summary>
        static bool IsGone(Exception e) => e is AppDomainUnloadedException or RemotingException;

    }

}
