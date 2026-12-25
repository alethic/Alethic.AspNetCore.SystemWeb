using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Web;
using System.Web.Hosting;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Shim.Hosting;
using Alethic.AspNetCore.SystemWeb.Shim.Interop;

using Microsoft.Win32.SafeHandles;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// Presents a <see cref="SystemWebRequest"/> to the classic ASP.NET pipeline and hands what it produces to the host,
/// through a <see cref="HostRequest"/>. Lives in the ASP.NET AppDomain.
/// </summary>
/// <remarks>
/// The response is buffered here and handed over once per flush, but for what it sends of large files, which the host reads
/// itself. The final flush is held back and handed over with the end of the request, so a buffered response costs one call.
/// </remarks>
class SystemWebWorkerRequest : HttpWorkerRequest
{

    /// <summary>
    /// The most of a file that is read into the response here; the host reads more as it sends it.
    /// </summary>
    const int SmallFileLength = 64 * 1024;

    readonly SystemWebRequest request;
    readonly HostRequest host;
    readonly string filePath;
    readonly string pathInfo;
    readonly string?[] knownRequestHeaders = new string?[RequestHeaderMaximum];
    readonly string[][] unknownRequestHeaders;
    readonly RequestUser? user;
    ClientCertificate? clientCertificate;

    int statusCode = 200;
    string statusDescription = "OK";
    readonly List<string> responseHeaderNames = new List<string>();
    readonly List<string> responseHeaderValues = new List<string>();
    readonly MemoryStream responseBody = new MemoryStream();
    readonly List<FilePart> responseFiles = new List<FilePart>();
    bool headersSent;
    bool finalFlushPending;
    bool closed;
    bool ended;

    // what kept ASP.NET from handing over part of a flush. It goes on as if it had, having said the length of that part, so that
    // nothing more may go out, and the response must not end as a whole one
    Exception? sendError;

    EndOfSendNotification? endOfSendCallback;
    object? endOfSendExtraData;

    public SystemWebWorkerRequest(SystemWebRequest request, HostRequest host)
    {
        this.request = request ?? throw new ArgumentNullException(nameof(request));
        this.host = host ?? throw new ArgumentNullException(nameof(host));

        // here, where their types load from the application's bin, and before anything else is taken: one that doesn't
        // fails the request before any of its code runs, and the log says which. An application that ASP.NET could not
        // initialize goes without: ASP.NET answers in its place, and what is wrong with it may keep the types from loading
        // too, as a web.config that doesn't parse does. ASP.NET must get the request even so, as it unloads such an AppDomain
        // only once it has answered one
        if (HostingEnvironment.InitializationException == null)
        {
            NativeValueReader.Deserialize("request value", request.ValueNames, request.Values);
        }
        else
        {
            request.ValueNames = [];
            request.Values = [];
        }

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

        // now, while the token is there to take over
        if (request.UserToken != IntPtr.Zero)
            user = new RequestUser(request.UserToken);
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

    /// <summary>
    /// Only for what ASP.NET doesn't find out by the other members. There is no site of IIS's for <c>INSTANCE_ID</c> and
    /// <c>INSTANCE_META_PATH</c> to name, and its number 1 may be another's.
    /// </summary>
    public override string? GetServerVariable(string name)
    {
        switch (name)
        {
            case "ALL_RAW":
                var b = new StringBuilder();
                for (var i = 0; i < request.HeaderNames.Length; i++)
                    b.Append(request.HeaderNames[i]).Append(": ").Append(request.HeaderValues[i]).Append("\r\n");
                return b.ToString();
            case "APPL_MD_PATH":
                return HttpRuntime.AppDomainAppId;
            case "CERT_COOKIE":
                return ClientCertificate?.Cookie;
            case "CERT_FLAGS":
                // present, and valid, as the server took it
                return request.ClientCertificate == null ? null : "1";
            case "CERT_ISSUER":
                return ClientCertificate?.Issuer;
            case "CERT_KEYSIZE":
                return GetHostVariable("HTTPS_KEYSIZE");
            case "CERT_SECRETKEYSIZE":
                return GetHostVariable("HTTPS_SECRETKEYSIZE");
            case "CERT_SERIALNUMBER":
                return ClientCertificate?.SerialNumber;
            case "CERT_SERVER_ISSUER":
                return GetHostVariable("HTTPS_SERVER_ISSUER");
            case "CERT_SERVER_SUBJECT":
                return GetHostVariable("HTTPS_SERVER_SUBJECT");
            case "CERT_SUBJECT":
                return ClientCertificate?.Subject;
            case "GATEWAY_INTERFACE":
                return "CGI/1.1";
            case "HTTPS":
                return request.IsHttps ? "on" : "off";
            case "LOGON_USER":
                return user?.Name;
            case "REMOTE_PORT":
                return request.RemotePort.ToString(CultureInfo.InvariantCulture);
            case "SERVER_PROTOCOL":
                return request.Protocol;
            case "SERVER_SOFTWARE":
                return "Alethic.AspNetCore.SystemWeb";
            default:
                return GetHostVariable(name);
        }
    }

    string? GetHostVariable(string name)
    {
        var index = Array.IndexOf(request.VariableNames, name);
        return index < 0 ? null : request.VariableValues[index];
    }

    /// <summary>
    /// The token of the account that signed in, or of the host's own for a request nobody did with.
    /// </summary>
    public override IntPtr GetUserToken() => ended ? IntPtr.Zero : (user ?? RequestUser.Host)?.Token ?? IntPtr.Zero;

    /// <summary>
    /// The client's certificate, if it has one, read only once something asks for it.
    /// </summary>
    ClientCertificate? ClientCertificate => clientCertificate ??= request.ClientCertificate == null ? null : new ClientCertificate(request.ClientCertificate);

    public override byte[] GetClientCertificate() => ClientCertificate?.Data ?? base.GetClientCertificate();

    public override byte[] GetClientCertificateBinaryIssuer() => ClientCertificate?.BinaryIssuer ?? base.GetClientCertificateBinaryIssuer();

    public override byte[] GetClientCertificatePublicKey() => ClientCertificate?.PublicKey ?? base.GetClientCertificatePublicKey();

    public override DateTime GetClientCertificateValidFrom() => ClientCertificate?.ValidFrom ?? base.GetClientCertificateValidFrom();

    public override DateTime GetClientCertificateValidUntil() => ClientCertificate?.ValidUntil ?? base.GetClientCertificateValidUntil();

    /// <summary>
    /// <c>X509_ASN_ENCODING</c>, the only one there is for certificates.
    /// </summary>
    public override int GetClientCertificateEncoding() => ClientCertificate == null ? base.GetClientCertificateEncoding() : 1;

    /// <summary>
    /// What the host read of the body before it handed the request over: all of a small one.
    /// </summary>
    public override byte[]? GetPreloadedEntityBody() => request.Body;

    public override bool IsEntireEntityBodyIsPreloaded() => request.IsBodyWhole;

    public override int GetTotalEntityBodyLength() => (int)Math.Min(request.BodyLength, int.MaxValue);

    public override int ReadEntityBody(byte[] buffer, int size) => ReadEntityBody(buffer, 0, size);

    /// <summary>
    /// Reads on in the body after the part that was preloaded, waiting for at least one byte, and returns 0 at its end only:
    /// throws if the client has gone before that, as ASP.NET would take what came for the whole body.
    /// </summary>
    public override int ReadEntityBody(byte[] buffer, int offset, int size)
    {
        CheckRange(buffer, offset, size);
        while (true)
        {
            var read = TryReadEntityBody(buffer, offset, size);
            if (read != NativeBridgeTable.Wait)
                return read;

            HostRequest.Wait(host.BodyReady);
        }
    }

    public override bool SupportsAsyncRead => true;

    public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback callback, object state)
    {
        CheckRange(buffer, offset, count);
        return HostAsyncResult.Begin(again => TryReadEntityBody(buffer, offset, count), host.BodyReady, callback, state);
    }

    public override int EndRead(IAsyncResult asyncResult) => ((HostAsyncResult)asyncResult).End();

    static void CheckRange(byte[] buffer, int offset, int size)
    {
        if (buffer == null)
            throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || offset > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(offset));
        if (size < 0 || size > buffer.Length - offset)
            throw new ArgumentOutOfRangeException(nameof(size));
    }

    /// <summary>
    /// Reads what there is, if any, into a range that has been checked. Returns how much, 0 at the end, or
    /// <see cref="NativeBridgeTable.Wait"/>.
    /// </summary>
    int TryReadEntityBody(byte[] buffer, int offset, int size)
    {
        if (request.IsBodyWhole || size == 0)
            return 0;

        var read = host.ReadBody(buffer, offset, size);
        if (read >= 0 || read == NativeBridgeTable.Wait)
            return read;

        throw new HttpException(-read, -read switch
        {
            408 => "The client sends the request's body too slowly for the server, whose limit is Kestrel's MinRequestBodyDataRate.",
            413 => "The request's body is larger than the server takes, whose limit is Kestrel's MaxRequestBodySize.",
            500 => "The server could not read the request's body. Its log has the details.",
            _ => "The client has gone, or has sent something malformed, before the end of the request's body.",
        });
    }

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
        if (length <= 0)
            return;

        try
        {
            responseBody.Write(data, 0, length);
        }
        catch (Exception e)
        {
            sendError = e;
            throw;
        }
    }

    public override void SendResponseFromFile(string filename, long offset, long length)
    {
        if (length == 0)
            return;

        FileStream? stream = null;
        try
        {
            // opened now, as whoever the request impersonates, whenever the host comes to read it, and until then nobody
            // changes it, as under IIS; it may be deleted, or another put in its place
            stream = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (length < 0)
                length = stream.Length - offset;

            if (length > SmallFileLength)
            {
                responseFiles.Add(new FilePart(stream, offset, length, (int)responseBody.Length));
                stream = null;
                return;
            }

            SendResponseFromStream(stream, offset, length);
        }
        catch (Exception e)
        {
            sendError = e;
            throw;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    public override void SendResponseFromFile(IntPtr handle, long offset, long length)
    {
        if (length == 0)
            return;

        try
        {
            // the caller's, which may be closed once this returns
            using var stream = new FileStream(new SafeFileHandle(handle, false), FileAccess.Read);
            SendResponseFromStream(stream, offset, length < 0 ? stream.Length - offset : length);
        }
        catch (Exception e)
        {
            sendError = e;
            throw;
        }
    }

    void SendResponseFromStream(FileStream stream, long offset, long length)
    {
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[(int)Math.Min(length, 64 * 1024)];
        while (length > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
            if (read <= 0)
                throw new EndOfStreamException($"A file in the response has become shorter: it ended {length} bytes early.");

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
        {
            finalFlushPending = true;
            return;
        }

        if (TryFlush(again: false) == NativeBridgeTable.Wait)
        {
            HostRequest.Wait(host.Room);
            TryFlush(again: true);
        }
    }

    public override bool SupportsAsyncFlush => true;

    public override IAsyncResult BeginFlush(AsyncCallback callback, object state) => HostAsyncResult.Begin(TryFlush, host.Room, callback, state);

    /// <summary>
    /// Ends a flush <see cref="BeginFlush"/> began; or one that System.Web began by itself, synchronously, as it does in
    /// the stages of a page where it may abort the thread, and may end only after them.
    /// </summary>
    public override void EndFlush(IAsyncResult asyncResult) => (asyncResult as HostAsyncResult)?.End();

    /// <summary>
    /// Hands over what there is of the response, or, called <paramref name="again"/> once the host has had room, finishes
    /// that. Returns <see cref="NativeBridgeTable.Wait"/> if there is none yet. Throws what IIS does, with the same error
    /// code, once the client has gone: an application that sends for as long as there is someone to send to ends by it. So does
    /// one whose response can't be whole any more. A client that leaves with the whole response fails only the next flush, not
    /// the one that brought it.
    /// </summary>
    int TryFlush(bool again)
    {
        if (sendError != null)
            throw new HttpException("The response can't go on, as part of it could not be sent: " + sendError.Message, sendError);

        var outcome = again ? host.FinishFlush() : Send(false);
        if (outcome == NativeBridgeTable.ClientGone)
            throw new HttpException("The remote host closed the connection. The error code is 0x800704CD.", unchecked((int)0x800704CD));

        return outcome;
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

    public override void EndOfRequest()
    {
        if (ended)
            return;

        ended = true;
        try
        {
            if (sendError == null && (finalFlushPending || closed))
                Send(true);
            else
                EndUnfinished();
        }
        catch (Exception e)
        {
            // the host must hear the end all the same, or the request never finishes there: as a failure, the response
            // being incomplete. There is no second end, should the first have reached the host. ASP.NET reports the
            // exception too, to its own health monitoring. A thread abort goes on to end the request, which says so, as a
            // Warning
            host.Fail();
            try
            {
                if (e is ThreadAbortException)
                    HostCallbacks.Log(HostCallbacks.Debug, LogEvents.EndAborted, host.Token, $"Handing the end of the response of ASP.NET AppDomain {HttpRuntime.AppDomainId} (host {host.Token}) to {GetUriPath()} to the host was cut short by a thread abort.");
                else
                    HostCallbacks.Log(HostCallbacks.Error, LogEvents.EndFailed, host.Token, $"Handing the end of the response of ASP.NET AppDomain {HttpRuntime.AppDomainId} (host {host.Token}) to {GetUriPath()} to the host failed.", e);
            }
            catch
            {
                // rethrown all the same
            }

            throw;
        }
        finally
        {
            CloseFiles();
            user?.Dispose();
            endOfSendCallback?.Invoke(this, endOfSendExtraData);
        }
    }

    /// <summary>
    /// Ends the request so that the response isn't taken for a whole one. ASP.NET was told that the client had gone, and sent no
    /// more, not even its final flush; or a flush failed, which ASP.NET tells nobody if it was the final one.
    /// </summary>
    void EndUnfinished()
    {
        if (sendError != null)
        {
            // the message built inside the guard, out of memory included: the end must reach the host all the same. A thread
            // abort that came as part of it was being sent is no failure to send: the request it ended says so, as a Warning
            try
            {
                if (sendError is ThreadAbortException)
                    HostCallbacks.Log(HostCallbacks.Debug, LogEvents.NotWholeAborted, host.Token, $"The response of ASP.NET AppDomain {HttpRuntime.AppDomainId} (host {host.Token}) to {GetUriPath()} is not whole, as a thread abort came while part of it was being sent.");
                else
                    HostCallbacks.Log(HostCallbacks.Error, LogEvents.NotWhole, host.Token, $"The response of ASP.NET AppDomain {HttpRuntime.AppDomainId} (host {host.Token}) to {GetUriPath()} is not whole, as part of it could not be sent.", sendError);
            }
            catch
            {

            }
        }

        host.Fail();
    }

    /// <summary>
    /// Whether ASP.NET has ended the request.
    /// </summary>
    public bool HasEnded => ended;

    /// <summary>
    /// The host's token of this AppDomain.
    /// </summary>
    protected long Token => host.Token;

    /// <summary>
    /// Whether the end of the request hands the host the error ASP.NET answered it with, for the host's log: see
    /// <see cref="NativeFlush.Error"/>. Not for a request that logs its error itself.
    /// </summary>
    protected virtual bool HandsOverError => true;

    /// <summary>
    /// The error ASP.NET answered the request with, as the application left it after its <c>Application_Error</c>, as text,
    /// and <paramref name="status"/> the status it stands for; <c>null</c> for none, one the application cleared, and a
    /// thread abort, which the end of the request reports itself. Throws nothing: an error that can't be told goes untold.
    /// </summary>
    string? GetError(out int status)
    {
        status = 0;
        try
        {
            // which ASP.NET passes with the notification it asks for at the end
            if (!HandsOverError || endOfSendExtraData is not HttpContext { Error: { } error } || error is ThreadAbortException)
                return null;

            status = ErrorStatus.Of(error);
            return error.ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The status the response went out with, once its headers have; 0 before.
    /// </summary>
    public int SentStatus => headersSent ? statusCode : 0;

    /// <summary>
    /// Hands over what ASP.NET has produced since the last flush, in one call for each large file and one for what comes
    /// after the last. Returns what the host answered to that one. Allocates everything before the first call, after which
    /// nothing interrupts it: a Send that fails leaves the response as it was, and no part of it goes twice.
    /// </summary>
    unsafe int Send(bool endOfRequest)
    {
        var reason = headersSent ? null : statusDescription;
        var headers = headersSent ? null : GetHeaderBlock();
        var room = endOfRequest ? null : host.Room;
        var errorStatus = 0;
        var error = endOfRequest ? GetError(out errorStatus) : null;
        var outcome = NativeBridgeTable.GoOn;
        try
        {

        }
        finally
        {
            fixed (char* r = reason)
            fixed (char* h = headers)
            fixed (char* x = error)
            fixed (byte* body = responseBody.GetBuffer())
            {
                var sent = 0;
                for (var i = 0; i <= responseFiles.Count; i++)
                {
                    var file = i < responseFiles.Count ? responseFiles[i] : null;
                    var length = (file?.Position ?? (int)responseBody.Length) - sent;
                    var flush = new NativeFlush() { Body = body + sent, BodyLength = length };
                    if (!headersSent)
                    {
                        flush.StatusCode = statusCode;
                        flush.Reason = r;
                        flush.ReasonLength = reason?.Length ?? 0;
                        flush.Headers = h;
                        flush.HeadersLength = headers!.Length;
                    }

                    if (file != null)
                    {
                        flush.File = file.Stream.SafeFileHandle.DangerousGetHandle();
                        flush.FileOffset = file.Offset;
                        flush.FileLength = file.Length;
                    }
                    else if (endOfRequest)
                    {
                        flush.End = 1;
                        if (error != null)
                        {
                            flush.Error = x;
                            flush.ErrorLength = error.Length;
                            flush.ErrorStatus = errorStatus;
                        }
                    }
                    else
                    {
                        flush.Room = room!.SafeWaitHandle.DangerousGetHandle();
                    }

                    outcome = host.Flush(&flush);
                    headersSent = true;
                    sent += length;
                }
            }

            responseBody.SetLength(0);
            CloseFiles();
        }

        return outcome;
    }

    /// <summary>
    /// The response's headers as the bridge holds them: see <see cref="NativeFlush.Headers"/>.
    /// </summary>
    string GetHeaderBlock()
    {
        // lengths, not delimiters: with header checking off, ASP.NET passes any character on, NUL included
        var b = new StringBuilder();
        for (var i = 0; i < responseHeaderNames.Count; i++)
        {
            AppendString(b, responseHeaderNames[i]);
            AppendString(b, responseHeaderValues[i]);
        }

        return b.ToString();
    }

    static void AppendString(StringBuilder b, string? s)
    {
        var length = s?.Length ?? 0;
        b.Append((char)(length >> 16)).Append((char)(length & 0xFFFF)).Append(s);
    }

    /// <summary>
    /// The host has handles of its own to those it was handed.
    /// </summary>
    void CloseFiles()
    {
        foreach (var file in responseFiles)
            file.Dispose();

        responseFiles.Clear();
    }

    public override bool HeadersSent() => headersSent || finalFlushPending;

    public override bool IsClientConnected() => host.IsClientConnected();

    public override void CloseConnection()
    {
        closed = true;
        host.CloseConnection();
    }

    /// <summary>
    /// Keeps what ASP.NET is to be told the end of the request with, and puts the host's values for the request in its
    /// <c>Items</c>. ASP.NET calls this with the request's new <see cref="HttpContext"/>, before any of the application's code
    /// runs for it, <c>Application_Start</c> and the modules' <c>Init</c> included, and outside every exception clause of its
    /// own, where a throw would leave the AppDomain's count of active requests up for good. Nothing here throws: the values
    /// are ready, and <c>Items</c> a <see cref="System.Collections.Hashtable"/>.
    /// </summary>
    public override void SetEndOfSendNotification(EndOfSendNotification callback, object extraData)
    {
        endOfSendCallback = callback;
        endOfSendExtraData = extraData;
        if (request.ValueNames.Length > 0 && extraData is HttpContext context)
            for (var i = 0; i < request.ValueNames.Length; i++)
                context.Items[request.ValueNames[i]] = request.Values[i];
    }

    #endregion

}
