namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// Which threads run an application's requests in ASP.NET, each from the call into ASP.NET until it returns, once the request
/// has ended, or an asynchronous page first awaits: dedicated threads, which run nothing else, or the host's thread pool. What
/// follows an <c>await</c> runs on .NET Framework's thread pool either way.
/// </summary>
public enum SystemWebThreads
{

    /// <summary>
    /// Dedicated threads, which the library keeps for calls into ASP.NET and runs nothing else on: one idle from an earlier
    /// request, or one started for this one. All the process's applications share them. A page that blocks, waiting for a
    /// database say, holds one of these, and the server goes on with its other requests on threads of its own, whatever the
    /// pages do. The thread pool needs no tuning, and <see cref="SystemWebApplicationOptions.MinPoolThreads"/>, which would
    /// tune it, fails the mapping. Each request goes from the server's thread to a dedicated one, and back.
    /// </summary>
    Dedicated,

    /// <summary>
    /// The host's thread pool, as under IIS. A request runs on the server's thread that brings it, with nothing handed over,
    /// or, if it has waited for something first, on another of the pool's. A page that blocks holds a thread that the server
    /// would run other requests on. So the pool has to start more threads without delay than the most pages that block at
    /// once, which an application asks for with <see cref="SystemWebApplicationOptions.MinPoolThreads"/>, or new requests, and
    /// the server's own work, wait for the pool to add threads, one or two a second at best. On a .NET 10
    /// host the pool is .NET 10's, not the one that the application's own code calls <c>ThreadPool</c>, and pages that wait for
    /// their clients, however fast, count among those that block. Kestrel's inline scheduling,
    /// <c>ApplicationSchedulingMode.Inline</c> on .NET Framework or its sockets' <c>UnsafePreferInlineScheduling</c> on
    /// .NET 10, fails the mapping, as does a 32-bit .NET 10 host.
    /// </summary>
    ThreadPool,

}
