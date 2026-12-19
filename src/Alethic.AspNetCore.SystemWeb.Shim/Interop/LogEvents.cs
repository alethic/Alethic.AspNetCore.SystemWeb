namespace Alethic.AspNetCore.SystemWeb.Shim.Interop;

/// <summary>
/// The event IDs of the .NET Framework side's lines, 401 to 499, which the host logs them with: one for each line, whatever
/// its text, so that a log can pick it out. In the order of docs/logging.md, which lists them; a new one takes the next
/// number, and none is ever given to another line.
/// </summary>
static class LogEvents
{

    /// <summary>
    /// The .NET Framework side has started, in the default AppDomain.
    /// </summary>
    public const int Ready = 401;

    /// <summary>
    /// The .NET Framework side could not start.
    /// </summary>
    public const int BootstrapFailed = 402;

    /// <summary>
    /// ASP.NET has created an AppDomain for an application, or set an integrated one up.
    /// </summary>
    public const int AppDomainUp = 403;

    /// <summary>
    /// The .NET Framework thread pool's limits, as ASP.NET has come up for an application.
    /// </summary>
    public const int ThreadPoolLimits = 404;

    /// <summary>
    /// ASP.NET lowered the thread pool's minimum as it came up, and the library put back the one that was set.
    /// </summary>
    public const int MinimumPutBack = 405;

    /// <summary>
    /// An application set to recycle <c>Overlapped</c> recycles as with <c>OnChange</c>.
    /// </summary>
    public const int RecyclesAsOnChange = 406;

    /// <summary>
    /// Nothing holds an AppDomain's unloading back until the host's calls into it have returned.
    /// </summary>
    public const int NoLastCall = 407;

    /// <summary>
    /// Whether ASP.NET has begun to unload an AppDomain could not be read.
    /// </summary>
    public const int TableUnreadable = 408;

    /// <summary>
    /// The process has an AppDomainManager of its own, so an integrated application's isn't ASP.NET's.
    /// </summary>
    public const int OtherAppDomainManager = 409;

    /// <summary>
    /// An assembly in the folder of an integrated application's host does not load.
    /// </summary>
    public const int HostAssemblyNotLoaded = 410;

    /// <summary>
    /// The host had read its .NET Framework configuration file before its integrated application started.
    /// </summary>
    public const int ConfigurationRead = 411;

    /// <summary>
    /// ASP.NET could not initialize an application.
    /// </summary>
    public const int NotInitialized = 412;

    /// <summary>
    /// Creating an ASP.NET AppDomain failed.
    /// </summary>
    public const int CreateFailed = 413;

    /// <summary>
    /// Starting an integrated application failed.
    /// </summary>
    public const int StartFailed = 414;

    /// <summary>
    /// An AppDomain began to unload as it was created, and was let go.
    /// </summary>
    public const int LetGo = 415;

    /// <summary>
    /// Unregistering the ISAPIRuntime of a new AppDomain failed.
    /// </summary>
    public const int UnregisterFailed = 416;

    /// <summary>
    /// An AppDomain failed to start, and starting to unload it failed too.
    /// </summary>
    public const int UnloadAfterFailureFailed = 417;

    /// <summary>
    /// What is queued to the .NET Framework thread pool has waited over a second for a thread.
    /// </summary>
    public const int ThreadPoolWaits = 418;

    /// <summary>
    /// What was queued to the thread pool, and waited, has run.
    /// </summary>
    public const int ThreadPoolRan = 419;

    /// <summary>
    /// Nothing watches whether the thread pool runs what is queued to it without delay.
    /// </summary>
    public const int ProbeNotStarted = 420;

    /// <summary>
    /// More of the thread pool's threads wait for their clients than the pool is given room for.
    /// </summary>
    public const int TooManyWaiting = 421;

    /// <summary>
    /// The thread pool keeps a lower minimum than the library asked for.
    /// </summary>
    public const int MinimumKeptLower = 422;

    /// <summary>
    /// Changing the thread pool's limits for a thread that waits for its client failed.
    /// </summary>
    public const int LimitsFailed = 423;

    /// <summary>
    /// A thread abort ended a request.
    /// </summary>
    public const int AbortEnded = 424;

    /// <summary>
    /// Processing a request failed.
    /// </summary>
    public const int ProcessingFailed = 425;

    /// <summary>
    /// A response is not whole, as part of it could not be sent.
    /// </summary>
    public const int NotWhole = 426;

    /// <summary>
    /// A response is not whole, as a thread abort came while part of it was being sent.
    /// </summary>
    public const int NotWholeAborted = 427;

    /// <summary>
    /// Handing the end of a response to the host failed.
    /// </summary>
    public const int EndFailed = 428;

    /// <summary>
    /// Handing the end of a response to the host was cut short by a thread abort.
    /// </summary>
    public const int EndAborted = 429;

    /// <summary>
    /// An AppDomain gets no account for requests without a signed-in user.
    /// </summary>
    public const int NoAnonymousAccount = 430;

    /// <summary>
    /// A thread came into an AppDomain with an abort or an interrupt still pending from before, which was cancelled.
    /// </summary>
    public const int PendingCancelled = 431;

    /// <summary>
    /// An AppDomain is unloading.
    /// </summary>
    public const int Unloading = 432;

    /// <summary>
    /// ASP.NET's <c>shutdownTimeout</c> has run out with calls of the host's still running in an AppDomain.
    /// </summary>
    public const int ShutdownTimeout = 433;

    /// <summary>
    /// Starting to unload an AppDomain failed.
    /// </summary>
    public const int ShutdownFailed = 434;

    /// <summary>
    /// Stopping the AppDomain of a host failed.
    /// </summary>
    public const int StopFailed = 435;

    /// <summary>
    /// Letting an AppDomain unload, once the host's last call into it had returned, failed.
    /// </summary>
    public const int ReleaseFailed = 436;

    /// <summary>
    /// Something an AppDomain compiled before it unloaded stays in Temporary ASP.NET Files.
    /// </summary>
    public const int CompiledKept = 437;

    /// <summary>
    /// ASP.NET is to unload an AppDomain, which serves until another has taken over.
    /// </summary>
    public const int ToUnload = 438;

    /// <summary>
    /// A request a new AppDomain was to warm up with failed.
    /// </summary>
    public const int WarmUpFailed = 439;

    /// <summary>
    /// The next AppDomain may not have translations that have changed.
    /// </summary>
    public const int TranslationsMayBeStale = 440;

    /// <summary>
    /// Objects of App_Code's types from before a change to it may not be readable.
    /// </summary>
    public const int AppCodeObjectsUnreadable = 441;

    /// <summary>
    /// What ASP.NET compiles for an AppDomain that is to unload is not all kept apart from the next one's.
    /// </summary>
    public const int CompiledNotApart = 442;

    /// <summary>
    /// ASP.NET goes on watching the files of an AppDomain that is to unload.
    /// </summary>
    public const int FilesStillWatched = 443;

    /// <summary>
    /// Holding off the unloading of an AppDomain failed, so it unloads.
    /// </summary>
    public const int HoldOffFailed = 444;

    /// <summary>
    /// Ending an integrated application failed.
    /// </summary>
    public const int IntegratedEndFailed = 445;

    /// <summary>
    /// A DomainUnload handler of an integrated application failed.
    /// </summary>
    public const int DomainUnloadHandlerFailed = 446;

    /// <summary>
    /// Calling the DomainUnload handlers of an integrated application failed.
    /// </summary>
    public const int DomainUnloadHandlersFailed = 447;

    /// <summary>
    /// A thread that an application has run on can't stop impersonating, so the process ends.
    /// </summary>
    public const int CannotStopImpersonating = 448;

}
