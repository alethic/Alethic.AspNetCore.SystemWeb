using System;

using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb.Logging;

/// <summary>
/// The host's messages about applications and their AppDomains: how each starts, recycles, warms up and stops. Event IDs
/// 100 to 199. None throws.
/// </summary>
sealed partial class ApplicationLog
{

    public const string Category = "Alethic.AspNetCore.SystemWeb.Applications";

    readonly ILogger logger;

    /// <param name="logger">The logger of <see cref="Category"/>, or one of the tests'.</param>
    public ApplicationLog(ILogger logger)
    {
        this.logger = new GuardedLogger(logger);
    }

    [LoggerMessage(101, LogLevel.Information, "{VirtualPath} at {PhysicalPath} is ASP.NET application {AppId}.")]
    public partial void Started(string virtualPath, string physicalPath, string appId);

    [LoggerMessage(102, LogLevel.Information, "ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) created in {Elapsed} ms.")]
    public partial void Created(string virtualPath, string physicalPath, long token, long elapsed);

    [LoggerMessage(103, LogLevel.Information, "ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) created and warmed up in {Elapsed} ms; it takes over from the last (host {Last}), which unloads once its requests have finished.")]
    public partial void TookOver(string virtualPath, string physicalPath, long token, long elapsed, long last);

    [LoggerMessage(104, LogLevel.Error, "Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed.")]
    public partial void CreateFailedAtStart(Exception exception, string virtualPath, string physicalPath);

    [LoggerMessage(105, LogLevel.Error, "Creating the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} failed; requests get 503 for the next {Seconds} s.")]
    public partial void CreateFailed(Exception exception, string virtualPath, string physicalPath, double seconds);

    [LoggerMessage(106, LogLevel.Warning, "ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it unloads the AppDomain, which it does after the first; then requests get 503 until {Seconds} s after this attempt, rather than each creating another AppDomain.")]
    public partial void HostingInitFailed(string virtualPath, string physicalPath, double seconds);

    [LoggerMessage(107, LogLevel.Warning, "ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it unloads the AppDomain.")]
    public partial void InitializationFailed(string virtualPath, string physicalPath);

    [LoggerMessage(108, LogLevel.Warning, "The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} began to unload as it was created {Count} times in a row, so requests get 503 for the next {Seconds} s. Does the application's start-up change its bin, App_Code, App_Browsers or web.config, or unload its AppDomain?")]
    public partial void AbandonedInARow(string virtualPath, string physicalPath, int count, double seconds);

    [LoggerMessage(109, LogLevel.Information, "The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still registered under app ID {AppId}; waiting up to {Seconds} s for it to go.")]
    public partial void PreviousRegistered(string virtualPath, string physicalPath, string appId, double seconds);

    [LoggerMessage(110, LogLevel.Warning, "The last ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} was still registered under app ID {AppId} after {Seconds} s, so no new one was created; requests get 503 until it goes.")]
    public partial void PreviousStillRegistered(string virtualPath, string physicalPath, string appId, double seconds);

    [LoggerMessage(111, LogLevel.Error, "Starting the ASP.NET application for {VirtualPath} at {PhysicalPath} in the host's AppDomain failed.")]
    public partial void IntegratedStartFailed(Exception exception, string virtualPath, string physicalPath);

    [LoggerMessage(112, LogLevel.Information, "ASP.NET application for {VirtualPath} at {PhysicalPath} started in the host's AppDomain in {Elapsed} ms.")]
    public partial void IntegratedStarted(string virtualPath, string physicalPath, long elapsed);

    [LoggerMessage(113, LogLevel.Warning, "ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the error until it ends the application, which stops the host.")]
    public partial void IntegratedInitializationFailed(string virtualPath, string physicalPath);

    [LoggerMessage(114, LogLevel.Critical, "The ASP.NET application for {VirtualPath} at {PhysicalPath} is ending, and can't start again in this process, so the host is stopping. The log has ASP.NET's reason.")]
    public partial void IntegratedEnding(string virtualPath, string physicalPath);

    [LoggerMessage(115, LogLevel.Error, "The ASP.NET application for {VirtualPath} at {PhysicalPath} has ended, and stopping the host failed.")]
    public partial void StopHostFailed(Exception exception, string virtualPath, string physicalPath);

    [LoggerMessage(116, LogLevel.Information, "The ASP.NET application for {VirtualPath} at {PhysicalPath} has ended in the host's AppDomain.")]
    public partial void IntegratedEnded(string virtualPath, string physicalPath);

    [LoggerMessage(117, LogLevel.Warning, "The application for {VirtualPath} at {PhysicalPath} recycles over and over: ASP.NET was to unload {Count} AppDomains in a row within {Settled} s of their taking over, so the next starts in {Seconds} s. Does the application's Application_End change its bin, App_Code, App_Browsers or web.config, or delete a folder?")]
    public partial void Unsettled(string virtualPath, string physicalPath, int count, double settled, double seconds);

    [LoggerMessage(118, LogLevel.Error, "A new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} could not take over, so the last one goes on serving, as it was; another attempt follows in {Seconds} s.")]
    public partial void TakeOverFailed(Exception exception, string virtualPath, string physicalPath, double seconds);

    [LoggerMessage(119, LogLevel.Error, "A new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} could not take over. The last one no longer serves, so the next request creates another.")]
    public partial void TakeOverFailedAlone(Exception exception, string virtualPath, string physicalPath);

    [LoggerMessage(120, LogLevel.Information, "The application for {VirtualPath} at {PhysicalPath} is to be offline, so its ASP.NET AppDomain unloads before another is there.")]
    public partial void Offline(string virtualPath, string physicalPath);

    [LoggerMessage(121, LogLevel.Warning, "The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still being created after {Seconds} s, so the last one unloads, as it may hold what the new one waits for. Requests wait until that is there.")]
    public partial void CreatingTooLong(string virtualPath, string physicalPath, double seconds);

    [LoggerMessage(122, LogLevel.Warning, "The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} has waited {Seconds} s for its turn, and the last one serves until it is there: ASP.NET creates them one at a time, and is still at another application's.")]
    public partial void WaitingForTurn(string virtualPath, string physicalPath, double seconds);

    [LoggerMessage(123, LogLevel.Warning, "The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still being created after {Seconds} s, and the last one serves until it is there, for {Limit} s at most. Does the application's start-up wait for something that one holds?")]
    public partial void CreatingSlowly(string virtualPath, string physicalPath, double seconds, double limit);

    [LoggerMessage(124, LogLevel.Warning, "The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} is still warming up after {Seconds} s, and the last one serves until it has. Does it wait for something that one holds?")]
    public partial void WarmingSlowly(string virtualPath, string physicalPath, double seconds);

    [LoggerMessage(125, LogLevel.Information, "The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) answered {Url} with {Status} in {Elapsed} ms.")]
    public partial void WarmedUp(string virtualPath, string physicalPath, long token, Uri url, int status, long elapsed);

    [LoggerMessage(126, LogLevel.Warning, "The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) answered {Url} with 404 in {Elapsed} ms: it has no such page to warm up. Is the URL in WarmUpUrls mistyped?")]
    public partial void WarmUpNotFound(string virtualPath, string physicalPath, long token, Uri url, long elapsed);

    [LoggerMessage(127, LogLevel.Information, "Stopping the ASP.NET application for {VirtualPath} at {PhysicalPath} with {Count} call(s) into ASP.NET still running; waiting up to {Timeout} for its AppDomains to unload.")]
    public partial void Stopping(string virtualPath, string physicalPath, int count, TimeSpan timeout);

    [LoggerMessage(128, LogLevel.Warning, "An ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} was still being created after {Timeout}; it will unload once created.")]
    public partial void StillCreating(string virtualPath, string physicalPath, TimeSpan timeout);

    [LoggerMessage(129, LogLevel.Warning, "The ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) did not unload within {Timeout}: ASP.NET had not begun to unload it.")]
    public partial void NotUnloadedNotBegun(string virtualPath, string physicalPath, long token, TimeSpan timeout);

    [LoggerMessage(130, LogLevel.Warning, "The ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) did not unload within {Timeout}: ASP.NET began to unload it {Seconds} s before, and {Count} call(s) into it were still running.")]
    public partial void NotUnloadedCalls(string virtualPath, string physicalPath, long token, TimeSpan timeout, double seconds, int count);

    [LoggerMessage(131, LogLevel.Warning, "The ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) did not unload within {Timeout}: ASP.NET began to unload it {Seconds} s before, and with no call into it running, waits for requests of its own to end, asynchronous ones say.")]
    public partial void NotUnloadedWaiting(string virtualPath, string physicalPath, long token, TimeSpan timeout, double seconds);

    [LoggerMessage(132, LogLevel.Information, "ASP.NET for {VirtualPath} at {PhysicalPath} stopped in {Elapsed} ms.")]
    public partial void Stopped(string virtualPath, string physicalPath, long elapsed);

    [LoggerMessage(133, LogLevel.Error, "Having the ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) serve until another has taken over failed, so it unloads.")]
    public partial void LeavingFailed(Exception exception, string virtualPath, string physicalPath, long token);

    [LoggerMessage(134, LogLevel.Debug, "The ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) retired with {Active} call(s) into it still running.")]
    public partial void Retired(string virtualPath, string physicalPath, long token, int active);

    [LoggerMessage(135, LogLevel.Information, "The ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) has unloaded, {Seconds} s after ASP.NET began to unload it.")]
    public partial void Unloaded(string virtualPath, string physicalPath, long token, double seconds);

    [LoggerMessage(136, LogLevel.Warning, "The ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) began to unload {Seconds} s ago, and is still loaded, with all it holds, though no call into it runs: ASP.NET waits for requests of its own to end, asynchronous ones say. Do its pages wait for something that doesn't come?")]
    public partial void StillLoaded(string virtualPath, string physicalPath, long token, double seconds);

}
