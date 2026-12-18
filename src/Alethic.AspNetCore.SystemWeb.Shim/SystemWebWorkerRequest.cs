using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web;

using Alethic.AspNetCore.SystemWeb.Shim.Hosting;
using Alethic.AspNetCore.SystemWeb.Shim.Interop;

using Microsoft.Win32.SafeHandles;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// Presents a <see cref="SystemWebRequest"/> to the classic ASP.NET pipeline and hands what it produces to an
/// <see cref="IResponseSink"/>. Lives in the ASP.NET AppDomain.
/// </summary>
/// <remarks>
/// The response is buffered here and handed over once per flush. The final flush is held back and handed over
/// with the end of the request, so a buffered response costs one call.
/// </remarks>
class SystemWebWorkerRequest : HttpWorkerRequest
{

    readonly SystemWebRequest request;
    readonly IResponseSink sink;
    readonly string filePath;
    readonly string pathInfo;
    readonly string?[] knownRequestHeaders = new string?[RequestHeaderMaximum];
    readonly string[][] unknownRequestHeaders;

    int statusCode = 200;
    string statusDescription = "OK";
    readonly List<string> responseHeaderNames = new List<string>();
    readonly List<string> responseHeaderValues = new List<string>();
    readonly MemoryStream responseBody = new MemoryStream();
    bool headersSent;
    bool finalFlushPending;
    bool ended;

    EndOfSendNotification? endOfSendCallback;
    object? endOfSendExtraData;

    public SystemWebWorkerRequest(SystemWebRequest request, IResponseSink sink)
    {
        this.request = request ?? throw new ArgumentNullException(nameof(request));
        this.sink = sink ?? throw new ArgumentNullException(nameof(sink));

        var unknown = new List<string[]>();
        for (var i = 0; i < request.HeaderNames.Length; i++)
        {
            var index = GetKnownRequestHeaderIndex(request.HeaderNames[i]);
            if (index >= 0)
                knownRequestHeaders[index] = request.HeaderValues[i];
            else
                unknown.Add(new[] { request.HeaderNames[i], request.HeaderValues[i] });
        }

        unknownRequestHeaders = unknown.ToArray();
        SplitPath(request.Path, out filePath, out pathInfo);
    }

    /// <summary>
    /// Splits <c>/Echo.aspx/extra</c> into the file path <c>/Echo.aspx</c> and the path info <c>/extra</c>. IIS splits at
    /// its handler mappings, whether or not a file is there; here the split is at the first dotted segment below the
    /// application's path that is an existing file, or is no folder and matches a handler's path in
    /// <c>system.web/httpHandlers</c>, as <c>elmah.axd</c> does in <c>/elmah.axd/stylesheet</c>.
    /// </summary>
    static void SplitPath(string path, out string filePath, out string pathInfo)
    {
        var appVirtualPath = HttpRuntime.AppDomainAppVirtualPath;
        var end = appVirtualPath != "/" && path.StartsWith(appVirtualPath + "/", StringComparison.OrdinalIgnoreCase) ? appVirtualPath.Length : 0;
        while (end < path.Length)
        {
            var next = path.IndexOf('/', end + 1);
            if (next < 0)
                break;

            var segment = path.Substring(end, next - end);
            if (segment.IndexOf('.') >= 0)
            {
                var prefix = path.Substring(0, next);
                var physical = MapPathCore(prefix);
                if (File.Exists(physical) || (HandlerPaths.IsMatch(prefix) && !Directory.Exists(physical)))
                {
                    filePath = prefix;
                    pathInfo = path.Substring(next);
                    return;
                }
            }

            end = next;
        }

        filePath = path;
        pathInfo = string.Empty;
    }

    /// <summary>
    /// Maps a virtual path in this application to its physical path.
    /// </summary>
    static string MapPathCore(string virtualPath)
    {
        var appPhysicalPath = HttpRuntime.AppDomainAppPath;
        var appVirtualPath = HttpRuntime.AppDomainAppVirtualPath;

        string mapped;
        if (string.IsNullOrEmpty(virtualPath) || virtualPath == "/" || string.Equals(virtualPath, appVirtualPath, StringComparison.OrdinalIgnoreCase))
            mapped = appPhysicalPath;
        else if (appVirtualPath != "/" && virtualPath.StartsWith(appVirtualPath + "/", StringComparison.OrdinalIgnoreCase))
            mapped = appPhysicalPath + virtualPath.Substring(appVirtualPath.Length + 1);
        else
            mapped = appPhysicalPath + virtualPath.TrimStart('/');

        mapped = mapped.Replace('/', '\\');
        if (mapped.EndsWith("\\", StringComparison.Ordinal) && !mapped.EndsWith(":\\", StringComparison.Ordinal))
            mapped = mapped.Substring(0, mapped.Length - 1);

        return mapped;
    }

    #region Request

    public override string GetUriPath() => request.Path;

    public override string GetQueryString() => request.QueryString;

    public override string GetRawUrl() => request.RawUrl;

    public override string GetHttpVerbName() => request.Method;

    public override string GetHttpVersion() => request.Protocol;

    public override string GetRemoteAddress() => request.RemoteAddress;

    public override int GetRemotePort() => request.RemotePort;

    public override string GetRemoteName() => request.RemoteAddress;

    public override string GetLocalAddress() => request.LocalAddress;

    public override int GetLocalPort() => request.LocalPort;

    public override bool IsSecure() => request.IsHttps;

    public override string GetServerName()
    {
        var host = knownRequestHeaders[HeaderHost];
        if (string.IsNullOrEmpty(host))
            return request.LocalAddress;

        // strip the port, minding IPv6 literals such as [::1]:5080
        var colon = host!.LastIndexOf(':');
        return colon > host.LastIndexOf(']') ? host.Substring(0, colon) : host;
    }

    public override string GetFilePath() => filePath;

    public override string GetFilePathTranslated() => MapPathCore(filePath);

    public override string GetPathInfo() => pathInfo;

    public override string GetAppPath() => HttpRuntime.AppDomainAppVirtualPath;

    public override string GetAppPathTranslated() => HttpRuntime.AppDomainAppPath;

    public override string MapPath(string virtualPath) => MapPathCore(virtualPath);

    public override string? GetKnownRequestHeader(int index) => knownRequestHeaders[index];

    public override string? GetUnknownRequestHeader(string name)
    {
        foreach (var header in unknownRequestHeaders)
            if (string.Equals(header[0], name, StringComparison.OrdinalIgnoreCase))
                return header[1];

        return null;
    }

    public override string[][] GetUnknownRequestHeaders() => unknownRequestHeaders;

    public override string? GetServerVariable(string name)
    {
        switch (name)
        {
            case "HTTPS":
                return request.IsHttps ? "on" : "off";
            case "SERVER_PROTOCOL":
                return request.Protocol;
            case "SERVER_SOFTWARE":
                return "Alethic.AspNetCore.SystemWeb";
            case "ALL_RAW":
                var b = new StringBuilder();
                for (var i = 0; i < request.HeaderNames.Length; i++)
                    b.Append(request.HeaderNames[i]).Append(": ").Append(request.HeaderValues[i]).Append("\r\n");
                return b.ToString();
            default:
                return null;
        }
    }

    /// <summary>
    /// The host reads the whole body before handing the request over, so it is all preloaded.
    /// </summary>
    public override byte[]? GetPreloadedEntityBody() => request.Body;

    public override bool IsEntireEntityBodyIsPreloaded() => true;

    public override int GetTotalEntityBodyLength() => request.Body?.Length ?? 0;

    public override int ReadEntityBody(byte[] buffer, int size) => 0;

    #endregion

    #region Response

    public override void SendStatus(int statusCode, string statusDescription)
    {
        this.statusCode = statusCode;
        this.statusDescription = statusDescription;
    }

    public override void SendKnownResponseHeader(int index, string value) => AddResponseHeader(GetKnownResponseHeaderName(index), value);

    public override void SendUnknownResponseHeader(string name, string value) => AddResponseHeader(name, value);

    /// <summary>
    /// ASP.NET reports the length of a fully buffered response here, and the base class drops it. Without it every
    /// response would go out chunked.
    /// </summary>
    public override void SendCalculatedContentLength(long contentLength) => AddResponseHeader("Content-Length", contentLength.ToString(CultureInfo.InvariantCulture));

    public override void SendCalculatedContentLength(int contentLength) => SendCalculatedContentLength((long)contentLength);

    void AddResponseHeader(string name, string value)
    {
        if (headersSent)
            return;

        responseHeaderNames.Add(name);
        responseHeaderValues.Add(value);
    }

    public override void SendResponseFromMemory(byte[] data, int length)
    {
        if (length > 0)
            responseBody.Write(data, 0, length);
    }

    public override void SendResponseFromFile(string filename, long offset, long length)
    {
        if (length == 0)
            return;

        using (var stream = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            SendResponseFromStream(stream, offset, length);
    }

    public override void SendResponseFromFile(IntPtr handle, long offset, long length)
    {
        if (length == 0)
            return;

        using (var stream = new FileStream(new SafeFileHandle(handle, false), FileAccess.Read))
            SendResponseFromStream(stream, offset, length);
    }

    void SendResponseFromStream(FileStream stream, long offset, long length)
    {
        if (length < 0)
            length = stream.Length - offset;

        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[(int)Math.Min(length, 64 * 1024)];
        while (length > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
            if (read <= 0)
                break;

            responseBody.Write(buffer, 0, read);
            length -= read;
        }
    }

    public override void FlushResponse(bool finalFlush)
    {
        if (ended)
            return;

        // the final flush goes out with EndOfRequest, in the same call
        if (finalFlush)
            finalFlushPending = true;
        else
            Send(false);
    }

    /// <summary>
    /// Has ASP.NET process the request, on this thread. The end may come after this returns, on another.
    /// </summary>
    /// <remarks>
    /// Past the queue in which ASP.NET would have it wait while the thread pool has fewer than 88 threads free per processor, as
    /// it does under IIS's classic pipeline. There requests run on that pool's threads; here the host has threads for them, and
    /// sees to how many run at once.
    /// </remarks>
    public virtual void Process()
    {
        if (HostingInternals.ProcessRequestNow is { } process)
            process(this);
        else
            HttpRuntime.ProcessRequest(this);
    }

    /// <summary>
    /// Ends the request, if it has not ended, as one whose response is incomplete: ASP.NET could not process it. Throws
    /// nothing.
    /// </summary>
    public void Fail()
    {
        ended = true;
        try
        {
            sink.Flush(-1, null, null, null, null, true);
        }
        catch
        {
            // the host has ended the request all the same
        }
    }

    public override void EndOfRequest()
    {
        if (ended)
            return;

        ended = true;
        try
        {
            Send(true);
        }
        catch (Exception e)
        {
            // the host must hear the end all the same, or the request never finishes there: as a failure, the response
            // being incomplete. The sink sends no second end, should the first have reached the host. ASP.NET reports
            // the exception too, to its own health monitoring
            Fail();
            HostCallbacks.TryLog(HostCallbacks.Error, "Handing the end of a response to the host failed: ", e);
            throw;
        }
        finally
        {
            endOfSendCallback?.Invoke(this, endOfSendExtraData);
        }
    }

    /// <summary>
    /// Hands over what ASP.NET has produced since the last flush. Allocates everything before the call, and changes
    /// nothing unless the call returns: a Send that fails leaves the response as it was.
    /// </summary>
    void Send(bool endOfRequest)
    {
        var body = responseBody.Length > 0 ? responseBody.ToArray() : null;
        if (headersSent)
            sink.Flush(0, null, null, null, body, endOfRequest);
        else
            sink.Flush(statusCode, statusDescription, responseHeaderNames.ToArray(), responseHeaderValues.ToArray(), body, endOfRequest);

        headersSent = true;
        responseBody.SetLength(0);
    }

    public override bool HeadersSent() => headersSent || finalFlushPending;

    public override bool IsClientConnected() => !ended && sink.IsClientConnected();

    // after the end the host may have freed the request
    public override void CloseConnection()
    {
        if (!ended)
            sink.CloseConnection();
    }

    public override void SetEndOfSendNotification(EndOfSendNotification callback, object extraData)
    {
        endOfSendCallback = callback;
        endOfSendExtraData = extraData;
    }

    #endregion

}
