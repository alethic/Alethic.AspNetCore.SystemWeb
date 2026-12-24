using System;
using System.Threading;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Gives the host's thread pool a minimum of threads for a test, as MinPoolThreads does for an application whose pages block,
/// but from the host's code, which a host may do too, and puts back what the pool had once no test needs one, as the option,
/// which holds for the life of the process, doesn't. On .NET 10 that is .NET 10's pool, the server's; a .NET Framework process
/// has only the one. The pages of tests that run at once add up.
/// </summary>
sealed class PoolMinimum : IDisposable
{

    // guards the fields below it: the pages of the tests that have a minimum now, and what the pool had before the first
    static readonly object minimumLock = new object();
    static int pages;
    static int threads;
    static int ports;

    readonly int count;

    PoolMinimum(int count)
    {
        this.count = count;
        lock (minimumLock)
        {
            if (pages == 0)
                ThreadPool.GetMinThreads(out threads, out ports);

            pages += count;
            Set();
        }
    }

    /// <summary>
    /// For a test that has <paramref name="pages"/> pages block at once, when the suite runs applications on the thread pool:
    /// 100 above them and those of the other tests that have a minimum, as the docs have a host do; and none otherwise.
    /// </summary>
    public static PoolMinimum? ForPagesThatBlock(int pages) => Suite.Threads == SystemWebThreads.ThreadPool ? new PoolMinimum(pages) : null;

    /// <summary>
    /// For a test that has <paramref name="pages"/> pages wait for their clients at once, on .NET 10, where each holds a thread
    /// of the server's pool while what it waits for, the host reading on or sending, needs one too: as
    /// <see cref="ForPagesThatBlock"/>, as the docs have a host count them. And none on .NET Framework, where the
    /// .NET Framework side gives the pool a thread more for each itself, and takes a minimum that it finds changed for the
    /// host's own.
    /// </summary>
    public static PoolMinimum? ForPagesThatWaitForClients(int pages) =>
#if NET
        ForPagesThatBlock(pages);
#else
        null;
#endif

    public void Dispose()
    {
        lock (minimumLock)
        {
            pages -= count;
            Set();
        }
    }

    static void Set() => ThreadPool.SetMinThreads(pages == 0 ? threads : Math.Max(threads, pages + 100), ports);

}
