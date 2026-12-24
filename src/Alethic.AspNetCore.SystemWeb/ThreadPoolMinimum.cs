using System;
using System.Threading;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// How many worker threads the host's thread pool starts without delay, at least, for the applications whose requests run on
/// it, as they ask with <see cref="SystemWebApplicationOptions.MinPoolThreads"/>. The process has the one pool, so the most
/// that any of them asks for holds for all, and nothing lowers it again, not even an application that stops: the applications
/// of a process mostly stop with it, and another may need it still.
/// </summary>
/// <remarks>
/// On a .NET 10 host the pool is .NET 10's, which nothing else of the library's or ASP.NET's sets: so it is set here, once,
/// as each application is mapped. On a .NET Framework host it is the process's one pool, whose minimum ASP.NET lowers each
/// time it comes up in an AppDomain, and whose limits the .NET Framework side keeps: so that side asks the host for the most
/// asked for each time ASP.NET has come up (<see cref="Interop.NativeBridgeTable.MinPoolThreads"/>), and gives the pool no
/// lower a minimum, as far as its maximum lets it; nothing here sets the pool beside it.
/// </remarks>
static class ThreadPoolMinimum
{

    // guards the field below it
    static readonly object gate = new object();
    static int most;

    /// <summary>
    /// The most that an application of the process has asked for; 0 if none has.
    /// </summary>
    public static int Most
    {
        get
        {
            lock (gate)
                return most;
        }
    }

    /// <summary>
    /// Takes what an application whose requests run on the thread pool asks for, as it is mapped: after every check that
    /// may refuse the mapping, so that a refused one changes no pool, and before its first AppDomain, so that on a
    /// .NET Framework host the .NET Framework side finds it in <see cref="Most"/> as ASP.NET comes up for it. A mapping can
    /// still fail after this, as an AppDomain that <see cref="SystemWebApplicationOptions.StartImmediately"/> creates may
    /// not start, and then leaves the pool as this set it. On a .NET 10 host, also gives .NET 10's pool the minimum asked
    /// for, if it has a lower one, as far as its maximum lets it, and says so in the log if the pool keeps a lower one; and
    /// starts watching that pool.
    /// </summary>
    public static void Add(SystemWebApplication application)
    {
        var asked = application.MinPoolThreads;
        if (asked > 0)
        {
#if NET
            int kept, maximum;
            lock (gate)
            {
                most = Math.Max(most, asked);

                // with as many I/O threads as it has: .NET 10 refuses a minimum of them above 1000. And no more worker threads
                // than its maximum, which is the host's: it would refuse a minimum above that, and with a lower maximum it
                // starts as many as it may have
                ThreadPool.GetMinThreads(out var minimum, out var ports);
                ThreadPool.GetMaxThreads(out maximum, out _);
                var least = Math.Min(asked, maximum);
                if (least > minimum)
                    ThreadPool.SetMinThreads(least, ports);

                // which tells, as a pool may keep a minimum other than it says
                ThreadPool.GetMinThreads(out kept, out _);
                ThreadPool.GetMaxThreads(out maximum, out _);
            }

            if (kept < asked)
                application.Logs.Threads.MinimumKeptLower(kept, asked, application.VirtualPath, application.PhysicalPath, maximum, WhyLower(asked, kept, maximum));
#else
            lock (gate)
                most = Math.Max(most, asked);
#endif
        }

#if NET
        ThreadPoolProbe.Start();
#endif
    }

#if NET

    /// <summary>
    /// Why .NET 10's pool keeps a lower minimum than <paramref name="asked"/>, as far as what it has tells. The library asks it
    /// for no more than its maximum, so the maximum is the reason only if the pool keeps that as its minimum; a pool that keeps
    /// fewer has refused what it was asked for, as it does with a minimum forced on it.
    /// </summary>
    static string WhyLower(int asked, int kept, int maximum) =>
        kept == 0 ? "the process runs on the Windows thread pool, which has no minimum" :
        kept >= Math.Min(asked, maximum) ? "the pool refuses a minimum above its maximum, which the library leaves as the host has it" :
        "a minimum forced on the pool, by System.Threading.ThreadPool.MinThreads in the host's runtimeconfig.json or DOTNET_ThreadPool_ForceMinWorkerThreads, keeps it so";

#endif

    /// <summary>
    /// Forgets what the process's applications have asked for, for a test, which puts back the pool's minimum itself.
    /// </summary>
    internal static void Reset()
    {
        lock (gate)
            most = 0;
    }

}
