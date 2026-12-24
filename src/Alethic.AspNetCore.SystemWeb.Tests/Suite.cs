using System;
using System.Threading;

using Alethic.AspNetCore.SystemWeb.Interop;

using Xunit;

[assembly: AssemblyFixture(typeof(Alethic.AspNetCore.SystemWeb.Tests.Suite))]

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What every test runs with, set up once before the first: every call that hands ASP.NET a request is to leave its thread
/// as it found it, or the host logs an error, which fails the test whose host it is. See
/// <see cref="ThreadSnapshot.CompareEveryCall"/>. With <c>SYSTEMWEB_TEST_THREADS=ThreadPool</c>, applications run on the
/// thread pool unless a test maps them otherwise; a value other than that or <c>Dedicated</c> fails the run.
/// </summary>
public sealed class Suite
{

    /// <summary>
    /// Which threads run applications' requests, unless a test maps them otherwise.
    /// </summary>
    public static readonly SystemWebThreads Threads = ReadThreads(Environment.GetEnvironmentVariable("SYSTEMWEB_TEST_THREADS"));

    /// <summary>
    /// The most worker threads the host's thread pool may have as the process starts, before ASP.NET first comes up: on
    /// .NET Framework the host's own, for a test that changes the maximum to put back. One read later may be ASP.NET's: it sets
    /// 100 per processor each time it comes up, and the .NET Framework side puts the host's back only once an application's
    /// requests run on the pool.
    /// </summary>
    public static int PoolMaximum { get; private set; }

    public Suite()
    {
        ThreadSnapshot.CompareEveryCall = true;
        SystemWebRegistration.DefaultThreads = Threads;
        ThreadPool.GetMaxThreads(out var most, out _);
        PoolMaximum = most;
    }

    /// <summary>
    /// The threads that <c>SYSTEMWEB_TEST_THREADS</c> names, or <see cref="SystemWebThreads.Dedicated"/> if it names none. A
    /// name the suite doesn't know, from an old script say, fails the run rather than have it run the default again.
    /// </summary>
    static SystemWebThreads ReadThreads(string? value) =>
        string.IsNullOrEmpty(value) || string.Equals(value, nameof(SystemWebThreads.Dedicated), StringComparison.OrdinalIgnoreCase) ? SystemWebThreads.Dedicated :
        string.Equals(value, nameof(SystemWebThreads.ThreadPool), StringComparison.OrdinalIgnoreCase) ? SystemWebThreads.ThreadPool :
        throw new InvalidOperationException($"SYSTEMWEB_TEST_THREADS is {value}, which is neither Dedicated nor ThreadPool.");

}
