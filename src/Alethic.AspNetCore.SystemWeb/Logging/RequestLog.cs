using System;
using System.Collections;
using System.Collections.Generic;

using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb.Logging;

/// <summary>
/// The host's messages about single requests: handing them to ASP.NET, reading their bodies, and writing ASP.NET's
/// responses. Event IDs 200 to 299. A request's path in them is all of it, with the path of the branch that maps the
/// application. None throws.
/// </summary>
sealed partial class RequestLog
{

    public const string Category = "Alethic.AspNetCore.SystemWeb.Requests";

    readonly ILogger logger;

    /// <param name="logger">The logger of <see cref="Category"/>, or one of the tests'.</param>
    public RequestLog(ILogger logger)
    {
        this.logger = new GuardedLogger(logger);
    }

    /// <summary>
    /// Has what is logged here, until the result is disposed, carry the request's ID and path as ASP.NET Core's own lines
    /// about the request do, under the same names: for what is logged off the request's own flow, on a thread of ASP.NET's
    /// say, which ASP.NET Core's scope doesn't reach.
    /// </summary>
    public IDisposable? BeginRequestScope(string requestId, string path) => logger.BeginScope(new RequestScope(requestId, path));

    [LoggerMessage(201, LogLevel.Debug, "No ASP.NET AppDomain could be had for the request to {Path}, so it is answered with 500.")]
    public partial void NoAppDomain(Exception exception, string path);

    [LoggerMessage(202, LogLevel.Debug, "Calling into the ASP.NET application for {VirtualPath} with the request to {Path} failed before ASP.NET had taken the request; it is tried again.")]
    public partial void CallFailed(Exception exception, string virtualPath, string path);

    [LoggerMessage(203, LogLevel.Debug, "Calling into the ASP.NET application for {VirtualPath} with the request to {Path} threw as it returned, after ASP.NET had taken the request, which goes on.")]
    public partial void CallFailedAfterTaken(Exception exception, string virtualPath, string path);

    [LoggerMessage(204, LogLevel.Error, "The request to {Path} could not be handed to the ASP.NET application for {VirtualPath} at {PhysicalPath}; it is answered with 500.")]
    public partial void NotHandedOver(Exception exception, string path, string virtualPath, string physicalPath);

    [LoggerMessage(205, LogLevel.Debug, "The body of the request to {Path} could not be read before ASP.NET got the request, so it is answered with {Status}.")]
    public partial void BodyRefused(Exception exception, string path, int status);

    [LoggerMessage(206, LogLevel.Error, "Reading the body of the request to {Path} before ASP.NET got the request failed, so it is answered with 500.")]
    public partial void BodyReadAheadFailed(Exception exception, string path);

    [LoggerMessage(207, LogLevel.Error, "Reading the body of the request to {Path} failed.")]
    public partial void BodyReadFailed(Exception exception, string path);

    [LoggerMessage(208, LogLevel.Error, "Reading the body of the request to {Path} for ASP.NET failed; the application's read throws HttpException 500.")]
    public partial void ReadForAspNetFailed(Exception exception, string path);

    [LoggerMessage(209, LogLevel.Error, "Receiving ASP.NET's response to {Path} failed; ASP.NET is told the client has gone.")]
    public partial void ReceiveFailed(Exception exception, string path);

    [LoggerMessage(210, LogLevel.Error, "Closing the connection of the request to {Path} for ASP.NET failed.")]
    public partial void CloseFailed(Exception exception, string path);

    [LoggerMessage(211, LogLevel.Error, "ASP.NET's {Callback} callback failed for a request the host could not find.")]
    public partial void UnknownRequest(Exception exception, string callback);

    [LoggerMessage(212, LogLevel.Warning, "Kestrel {Version} over connections of {Transport} lacks fields of Kestrel 2.3's HTTP layer or sockets transport that say at once that the server takes no more of a response: a flush of ASP.NET's that waited for a slow client may go on once that client has gone, as if all of the response had gone out.")]
    public partial void MissingServerState(Version? version, string? transport);

    [LoggerMessage(213, LogLevel.Warning, "ASP.NET's response to {Path} is longer than its Content-Length says, and ends there.")]
    public partial void Overlong(string path);

    [LoggerMessage(214, LogLevel.Warning, "Dropped the {Header} header, which Kestrel refused, from the response to {Path}: {Reason}")]
    public partial void HeaderDropped(string header, string path, string reason);

    [LoggerMessage(215, LogLevel.Debug, "The response to {Path} was cut short.")]
    public partial void CutShort(Exception exception, string path);

    [LoggerMessage(216, LogLevel.Debug, "ASP.NET could not finish its response to {Path}, which is answered with 500 if none of it had gone out, and otherwise cut short: its client had gone, or the .NET Framework side has logged why.")]
    public partial void Unfinished(Exception exception, string path);

    [LoggerMessage(217, LogLevel.Error, "Writing ASP.NET's response to {Path} failed; it is answered with 500.")]
    public partial void WriteFailed(Exception exception, string path);

    [LoggerMessage(218, LogLevel.Error, "Writing ASP.NET's response to {Path} failed after {Bytes} bytes of its body had gone out; the connection is aborted, so the client sees the response cut short.")]
    public partial void WriteFailedAfterStart(Exception exception, string path, long bytes);

    [LoggerMessage(219, LogLevel.Error, "The ASP.NET application for {VirtualPath} at {PhysicalPath} failed on {Method} {Path}, and answered {Status}: {Count} since the last of these lines.")]
    public partial void ApplicationFailed(Exception exception, string virtualPath, string physicalPath, string method, string path, int status, int count);

    [LoggerMessage(220, LogLevel.Debug, "The ASP.NET application for {VirtualPath} at {PhysicalPath} answered {Method} {Path} with an error that says the request was at fault: {Status}.")]
    public partial void RequestAtFault(Exception exception, string virtualPath, string physicalPath, string method, string path, int status);

    [LoggerMessage(221, LogLevel.Debug, "The ASP.NET application for {VirtualPath} at {PhysicalPath} failed on {Method} {Path}, whose client has gone.")]
    public partial void FailedForGoneClient(Exception exception, string virtualPath, string physicalPath, string method, string path);

    /// <summary>
    /// A request's ID and path, as ASP.NET Core's scope for a request has them: <c>RequestId</c> and <c>RequestPath</c>.
    /// </summary>
    sealed class RequestScope : IReadOnlyList<KeyValuePair<string, object>>
    {

        readonly string requestId;
        readonly string path;

        public RequestScope(string requestId, string path)
        {
            this.requestId = requestId;
            this.path = path;
        }

        public int Count => 2;

        public KeyValuePair<string, object> this[int index] => index switch
        {
            0 => new KeyValuePair<string, object>("RequestId", requestId),
            1 => new KeyValuePair<string, object>("RequestPath", path),
            _ => throw new ArgumentOutOfRangeException(nameof(index)),
        };

        public IEnumerator<KeyValuePair<string, object>> GetEnumerator()
        {
            yield return this[0];
            yield return this[1];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => $"RequestPath:{path} RequestId:{requestId}";

    }

}
