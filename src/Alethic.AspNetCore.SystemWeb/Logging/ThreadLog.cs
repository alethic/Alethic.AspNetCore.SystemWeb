using System;

using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb.Logging;

/// <summary>
/// The host's messages about the threads that run applications. Event IDs 300 to 399, 399 for the tests alone. None throws.
/// </summary>
sealed partial class ThreadLog
{

    public const string Category = "Alethic.AspNetCore.SystemWeb.Threads";

    readonly ILogger logger;

    /// <param name="logger">The logger of <see cref="Category"/>, or one of the tests'.</param>
    public ThreadLog(ILogger logger)
    {
        this.logger = new GuardedLogger(logger);
    }

    [LoggerMessage(301, LogLevel.Warning, "Requests to the ASP.NET application for {VirtualPath} at {PhysicalPath} wait, as it has all {Count} threads it may have at once: see MaxConcurrentThreads. Do its pages wait for something that doesn't come?")]
    public partial void ThreadsTaken(string virtualPath, string physicalPath, int count);

    [LoggerMessage(302, LogLevel.Warning, "Requests to the ASP.NET application for {VirtualPath} at {PhysicalPath} get 503, as {Count} wait for a thread already, as many as its appRequestQueueLimit lets wait. Do its pages wait for something that doesn't come?")]
    public partial void QueueFull(string virtualPath, string physicalPath, int count);

    [LoggerMessage(303, LogLevel.Error, "No thread could be started to start the ASP.NET application for {VirtualPath} at {PhysicalPath} on, so requests that find no AppDomain of it are answered with 500: {Count} since the last of these lines.")]
    public partial void NoThread(Exception exception, string virtualPath, string physicalPath, int count);

    [LoggerMessage(304, LogLevel.Debug, "One of the threads that run ASP.NET's requests ended by {Cause}, which came after its last call into ASP.NET had returned; nothing it was given is lost.")]
    public partial void ThreadEnded(string cause);

    [LoggerMessage(305, LogLevel.Information, "The ASP.NET application for {VirtualPath} at {PhysicalPath} runs its requests on dedicated threads, {Count} at most at once in an AppDomain.")]
    public partial void OnDedicatedThreads(string virtualPath, string physicalPath, int count);

    [LoggerMessage(306, LogLevel.Information, "The ASP.NET application for {VirtualPath} at {PhysicalPath} runs its requests on {Pool}, {Count} at most at once in an AppDomain. The pool starts {MinThreads} worker threads without delay and has {MaxThreads} at most, with {Processors} processors to run them on; a page that blocks holds one. The application asks for {MinPoolThreads} with MinPoolThreads, and the most that an application of the process asks for is {MostMinPoolThreads}.")]
    public partial void OnThreadPool(string virtualPath, string physicalPath, int count, string pool, int minThreads, int maxThreads, int processors, int minPoolThreads, int mostMinPoolThreads);

    [LoggerMessage(307, LogLevel.Warning, ".NET 10's thread pool starts {Kept} worker threads without delay, not the {Asked} that the ASP.NET application for {VirtualPath} at {PhysicalPath} asks for with MinPoolThreads, and has {MaxThreads} at most: {Reason}. Should more pages block than that, what is queued to the pool waits, and the server's own work with it: for the pool to add threads, one or two a second at best, or, once it has as many as it may have, for one of them to come free.")]
    public partial void MinimumKeptLower(int kept, int asked, string virtualPath, string physicalPath, int maxThreads, string reason);

    [LoggerMessage(308, LogLevel.Warning, "What is queued to .NET 10's thread pool has waited over a second for a thread: it has {Threads} threads, which are busy, and {Pending} work items wait. Beyond the {MinThreads} it starts without delay it adds threads one or two a second at best, {MaxThreads} at most. What runs on it waits meanwhile: the server's own work, and the pages of the applications on the thread pool. {Calls} calls into ASP.NET run now, whichever application's. Do pages block, on a task's Result say, or wait for something slow? Raise MinPoolThreads, in the options of an application on the thread pool, above the most pages that block at once; a busy processor slows the pool too. It waited so {Untold} more times since the last of these lines.")]
    public partial void PoolWaits(int threads, long pending, int minThreads, int maxThreads, int calls, int untold);

    [LoggerMessage(309, LogLevel.Information, "What was queued to .NET 10's thread pool ran after {Seconds} s.")]
    public partial void PoolRan(double seconds);

    [LoggerMessage(310, LogLevel.Warning, "Nothing watches whether .NET 10's thread pool runs what is queued to it without delay.")]
    public partial void ProbeNotStarted(Exception exception);

    /// <summary>
    /// For the tests alone, which have every call that hands ASP.NET a request compared: see
    /// <see cref="Interop.ThreadSnapshot.CompareEveryCall"/>.
    /// </summary>
    [LoggerMessage(399, LogLevel.Error, "The call into the ASP.NET application for {VirtualPath} with the request to {Path} left its thread changed: {Changes}.")]
    public partial void ThreadChanged(string virtualPath, string path, string changes);

}
