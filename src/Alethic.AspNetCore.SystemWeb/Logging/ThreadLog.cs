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

    [LoggerMessage(306, LogLevel.Information, "The ASP.NET application for {VirtualPath} at {PhysicalPath} runs its requests on {Pool}, {Count} at most at once in an AppDomain. The pool starts {MinThreads} worker threads without delay and has {MaxThreads} at most, with {Processors} processors to run them on; a page that blocks holds one.")]
    public partial void OnThreadPool(string virtualPath, string physicalPath, int count, string pool, int minThreads, int maxThreads, int processors);

    /// <summary>
    /// For the tests alone, which have every call that hands ASP.NET a request compared: see
    /// <see cref="Interop.ThreadSnapshot.CompareEveryCall"/>.
    /// </summary>
    [LoggerMessage(399, LogLevel.Error, "The call into the ASP.NET application for {VirtualPath} with the request to {Path} left its thread changed: {Changes}.")]
    public partial void ThreadChanged(string virtualPath, string path, string changes);

}
