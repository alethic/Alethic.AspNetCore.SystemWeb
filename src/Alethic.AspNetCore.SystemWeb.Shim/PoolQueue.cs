using System.Diagnostics;
using System.Threading;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// The queue of the AppDomain this is created in, in .NET Framework's thread pool, as <see cref="ThreadPoolProbe"/> watches
/// it: nothing is queued to it, one at a time, and this keeps when that ran. Each AppDomain has a queue of its own, which
/// <see cref="ThreadPool.UnsafeQueueUserWorkItem(WaitCallback, object)"/> always uses, whichever thread calls it, and the pool
/// serves the queues in turn. The times are the Stopwatch's, which is one clock for every AppDomain of the process.
/// </summary>
/// <remarks>
/// What is queued reads the clock as it runs, and only then stores the time: so 0 says that nothing has been stored yet, not
/// quite that it has not run. Should it be preempted between the two, across a look, the look finds it waiting a little
/// longer than it did, and a wait just under two seconds may be told of, with a figure a little under two seconds after it.
/// The time is written and read with <see cref="Interlocked"/>, so it doesn't tear in a 32-bit process.
/// </remarks>
sealed class PoolQueue
{

    // what is queued: it keeps when it ran, and nothing in it can throw, as Stopwatch's static constructor has run in this
    // AppDomain by then
    static readonly WaitCallback run = state => Interlocked.Exchange(ref ((PoolQueue)state).ran, Stopwatch.GetTimestamp());

    // when what was queued last ran, by the Stopwatch; 0 until it has
    long ran;

    /// <summary>
    /// Queues nothing to the pool, from this AppDomain, so into its own queue, and returns when it did, by the Stopwatch. Never
    /// called while what was queued before is still to run.
    /// </summary>
    public long Queue()
    {
        Interlocked.Exchange(ref ran, 0);
        var queued = Stopwatch.GetTimestamp();
        ThreadPool.UnsafeQueueUserWorkItem(run, this);
        return queued;
    }

    /// <summary>
    /// When what <see cref="Queue"/> queued last ran, by the Stopwatch; 0 until it has.
    /// </summary>
    public long Ran => Interlocked.Read(ref ran);

}
