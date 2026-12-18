using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb.Logging;

/// <summary>
/// One host's loggers for the library, a category for each concern, all under the library's own,
/// <c>Alethic.AspNetCore.SystemWeb</c>, which a filter on that covers. None throws.
/// </summary>
sealed class SystemWebLogs
{

    /// <summary>
    /// The category of what the .NET Framework side logs.
    /// </summary>
    public const string FrameworkCategory = "Alethic.AspNetCore.SystemWeb.Shim";

    public SystemWebLogs(ILoggerFactory factory)
    {
        Applications = new ApplicationLog(factory.CreateLogger(ApplicationLog.Category));
        Requests = new RequestLog(factory.CreateLogger(RequestLog.Category));
        Threads = new ThreadLog(factory.CreateLogger(ThreadLog.Category));
        Framework = new GuardedLogger(factory.CreateLogger(FrameworkCategory));
    }

    public ApplicationLog Applications { get; }

    public RequestLog Requests { get; }

    public ThreadLog Threads { get; }

    /// <summary>
    /// Where what the .NET Framework side logs goes.
    /// </summary>
    public ILogger Framework { get; }

}
