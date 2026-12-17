using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Text;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

#if NET
using Microsoft.AspNetCore.Connections.Features;
#endif

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// Terminal middleware for one classic ASP.NET application: hands each request to ASP.NET in the .NET Framework
/// runtime, in this process, and writes what comes back to the server.
/// </summary>
sealed class SystemWebMiddleware
{

    const int MaxAttempts = 3;

    /// <summary>
    /// The characters a Windows file name can't hold; the same on .NET Framework and .NET 10.
    /// </summary>
    static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    /// <summary>
    /// The last chunk of a chunked body.
    /// </summary>
    static readonly byte[] LastChunk = Encoding.ASCII.GetBytes("0\r\n\r\n");

    readonly SystemWebApplication application;
    readonly ILogger logger;

    public SystemWebMiddleware(SystemWebApplication application, ILogger logger)
    {
        this.application = application;
        this.logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // the application's own URL without its slash: Map has moved all of /legacy into PathBase
        if (!context.Request.Path.HasValue && context.Request.PathBase.HasValue)
        {
            RedirectToFolder(context, context.Request.PathBase);
            return;
        }

        // the path within the application, in the form IIS would hand ASP.NET
        var decoded = context.Request.Path.HasValue ? context.Request.Path.Value! : "/";
        var relative = Canonicalize(decoded);
        if (relative == null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (IsHidden(relative))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (IsFolderWithoutSlash(relative))
        {
            RedirectToFolder(context, context.Request.PathBase.Add(new PathString(relative)));
            return;
        }

        // HTTP.sys makes a path canonical before IIS picks an application or applies a rule, but ASP.NET Core routed
        // this request, Map and any middleware before this alike, on the path as Kestrel decoded it, which may miss an
        // application, or a check, that the canonical path would meet. So it is not served here: it goes to its
        // canonical path, and the request that follows is routed on the path ASP.NET gets
        if (!string.Equals(relative, decoded, StringComparison.Ordinal))
        {
            RedirectToCanonical(context, context.Request.PathBase.Add(new PathString(relative)));
            return;
        }

        var path = Combine(application.VirtualPath, ApplyDefaultDocument(relative));
        var (buffer, length) = await RequestWriter.WriteAsync(context, path);
        try
        {
            var state = new RequestState(context);
            var pump = PumpAsync(state);

            var outcome = Dispatch(state, buffer, length);
            if (outcome != 1)
            {
                // never accepted, so nothing will call back with this request's ID
                state.Chunks.Writer.TryComplete();
                await pump;
                state.Free();
                context.Response.StatusCode = outcome == 0 ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status500InternalServerError;
                return;
            }

            // ASP.NET may finish after ProcessRequest returns; the end of the request completes the pump
            await pump;
            state.Free();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Calls into the application's current AppDomain. Returns 1 accepted, 0 refused (the application has stopped,
    /// every AppDomain tried was going, there was none to call yet, or an attempt to create one failed moments ago), -1
    /// failed (creating an AppDomain, or the call). ASP.NET runs the synchronous part of the request on this thread.
    /// </summary>
    unsafe int Dispatch(RequestState state, byte[] buffer, int length)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            HostSlot? slot;
            try
            {
                slot = application.GetHost();
            }
            catch (Exception e)
            {
                // GetHost has logged why; no AppDomain has seen this request's ID, so the caller can free it
                logger.LogDebug(e, "No ASP.NET AppDomain for {Path}.", state.Context.Request.Path);
                return -1;
            }

            if (slot == null)
                return 0;

            if (!slot.TryEnter())
                continue;

            try
            {
                int result;
                fixed (byte* p = buffer)
                    result = slot.ProcessRequest(p, length, state.Id);

                if (result != 0)
                    return result;

                // ASP.NET is unloading this AppDomain: the next GetHost creates another
                slot.MarkRetired();
            }
            finally
            {
                slot.Exit();
            }
        }

        return 0;
    }

    /// <summary>
    /// Writes ASP.NET's flushes to the response as they arrive, until the end of the request, and acts on its
    /// <c>Response.Close()</c> after the flushes before it. Keeps draining after a write fails, so ASP.NET never waits
    /// on a full queue.
    /// </summary>
    async Task PumpAsync(RequestState state)
    {
        var context = state.Context;
        var response = context.Response;
        var broken = false;
        var bodiless = false;
        var chunked = false;
        var closing = false;

        while (await state.Chunks.Reader.WaitToReadAsync())
        {
            while (state.Chunks.Reader.TryRead(out var chunk))
            {
                try
                {
                    if (broken)
                        continue;

                    if (chunk.Close)
                    {
                        if (response.HasStarted)
                        {
                            // the response ends in order, rather than in Kestrel's abort, which would drop what is still on
                            // its way. The connection stays in step: the host has read the whole request body, which is
                            // what the close protects under IIS
                            closing = true;
#if NET
                            // Kestrel 10 then closes the connection, though not one over HTTP/2 or HTTP/3, which other
                            // requests share; Kestrel 2.3 can't once the head has gone out
                            if (HttpProtocol.IsHttp11(context.Request.Protocol) || HttpProtocol.IsHttp10(context.Request.Protocol))
                                context.Features.Get<IConnectionLifetimeNotificationFeature>()?.RequestClose();
#endif
                        }
                        else
                        {
                            // nothing flushed before it to keep: the connection drops, as IIS resets it
                            broken = true;
                            context.Abort();
                        }

                        continue;
                    }

                    if (chunk.StatusCode != 0)
                    {
                        bodiless = ApplyHead(context, chunk);
                        chunked = !bodiless && IsChunked(response.Headers["Transfer-Encoding"]);
                    }

                    // none where there can be none: Kestrel refuses it, and for HEAD it is only ASP.NET's chunk framing;
                    // and none after a close, for which ASP.NET sends none
                    if (chunk.Body is { } body && !bodiless && !closing)
                        await response.Body.WriteAsync(body, 0, chunk.BodyLength);

                    // ASP.NET frames its chunks itself, and after a close leaves out the last
                    if (chunk.End && closing && chunked)
                        await response.Body.WriteAsync(LastChunk, 0, LastChunk.Length);

                    if (!chunk.End)
                        await response.Body.FlushAsync();
                }
                catch (Exception e)
                {
                    broken = true;
                    Fail(context, e);
                }
                finally
                {
                    if (chunk.Body is { } body)
                        ArrayPool<byte>.Shared.Return(body);
                }
            }
        }
    }

    /// <summary>
    /// Applies ASP.NET's status and headers to the response, dropping any header Kestrel refuses. Returns whether the
    /// response cannot have a body: one to HEAD, or a 1xx, 204, 205 or 304. Kestrel refuses ASP.NET's framing on such a
    /// response, so it goes without <c>Transfer-Encoding</c>. HEAD and 304 keep <c>Content-Length</c>, the length a GET
    /// would have; a 205 says 0, which Kestrel 2.3 would not add; 1xx and 204 have none.
    /// </summary>
    bool ApplyHead(HttpContext context, ResponseChunk chunk)
    {
        var response = context.Response;
        var status = chunk.StatusCode;
        response.StatusCode = status;
        if (chunk.Reason != null)
            context.Features.Get<IHttpResponseFeature>()!.ReasonPhrase = chunk.Reason;

        var lengthless = status < 200 || status == 204 || status == 205;
        var bodiless = lengthless || status == 304 || HttpMethods.IsHead(context.Request.Method);
        if (status == 205)
            response.ContentLength = 0;

        // alternating names and values; Append, as ASP.NET sends one Set-Cookie per cookie
        var headers = chunk.Headers!;
        for (var i = 0; i + 1 < headers.Length; i += 2)
        {
            var name = headers[i];
            if (bodiless && string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                continue;
            if (lengthless && string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;

#if NET
            var value = headers[i + 1];
#else
            // Kestrel 2.3 refuses a tab, where a field value reads a space the same
            var value = headers[i + 1].Replace('\t', ' ');
#endif

            try
            {
                response.Headers.Append(name, value);
            }
            catch (InvalidOperationException e)
            {
                // Kestrel checks a value before it stores it, so the rest of the response stands. The value, which may be
                // a secret, stays out of the log: Kestrel's message names only the character, or a bad Content-Length
                logger.LogWarning("Dropped the {Header} header, which Kestrel refused, from the response to {Path}: {Reason}", name, context.Request.Path, e.Message);
            }
        }

        return bodiless;
    }

    /// <summary>
    /// Whether the last transfer coding is chunked, as Kestrel reads <c>Transfer-Encoding</c>; Kestrel then leaves the
    /// chunks, the last included, to the application.
    /// </summary>
    static bool IsChunked(string? transferEncoding)
    {
        var last = transferEncoding?.Substring(transferEncoding.LastIndexOf(',') + 1);
        return string.Equals(last?.Trim(), "chunked", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Ends a response the pump cannot finish, so that the client never takes it for a whole one: as a 500 if nothing
    /// has gone out yet, otherwise by aborting the connection, which also tells ASP.NET the client has gone. Throws
    /// nothing, as the pump must keep draining.
    /// </summary>
    void Fail(HttpContext context, Exception e)
    {
        try
        {
            // the client has gone, which has ended the response already
            if (context.RequestAborted.IsCancellationRequested || e is IOException or OperationCanceledException)
            {
                logger.LogDebug(e, "Writing the response to {Path} failed.", context.Request.Path);
                return;
            }

            if (!context.Response.HasStarted)
            {
                context.Response.Headers.Clear();
                context.Features.Get<IHttpResponseFeature>()!.ReasonPhrase = null;
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                logger.LogError(e, "Writing ASP.NET's response to {Path} failed; it is answered with 500.", context.Request.Path);
                return;
            }

            logger.LogWarning(e, "Writing ASP.NET's response to {Path} failed after it had started; the connection is aborted.", context.Request.Path);
        }
        catch
        {
            // a response that can no longer be reset, or a logger that throws: abort it all the same
        }

        context.Abort();
    }

    /// <summary>
    /// Puts a decoded path in the form HTTP.sys hands IIS, and ASP.NET makes of any path it gets. Kestrel decodes
    /// <c>%5C</c> to a backslash and resolves dot segments only between slashes, so here backslashes become slashes,
    /// empty and <c>.</c> segments go, and each <c>..</c> takes the segment before it. Returns <c>null</c> when a
    /// <c>..</c> would climb above the application.
    /// </summary>
    static string? Canonicalize(string relative)
    {
        var segments = new List<string>();
        foreach (var segment in relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                if (segments.Count == 0)
                    return null;

                segments.RemoveAt(segments.Count - 1);
            }
            else if (segment != ".")
            {
                segments.Add(segment);
            }
        }

        var canonical = "/" + string.Join("/", segments);
        var slash = relative.EndsWith("/", StringComparison.Ordinal) || relative.EndsWith("\\", StringComparison.Ordinal);
        return segments.Count > 0 && slash ? canonical + "/" : canonical;
    }

    bool IsHidden(string relative)
    {
        foreach (var segment in relative.Split(['/'], StringSplitOptions.RemoveEmptyEntries))
        {
            // the name Windows would open: bin., "bin " and bin::$INDEX_ALLOCATION are all bin
            var colon = segment.IndexOf(':');
            var name = (colon < 0 ? segment : segment.Substring(0, colon)).TrimEnd('.', ' ');

            foreach (var hidden in application.Options.HiddenSegments)
                if (string.Equals(name, hidden, StringComparison.OrdinalIgnoreCase))
                    return true;
        }

        return false;
    }

    // MapPath's null, for a path that names nothing in the folder, is no folder: Directory.Exists(null) is false
    bool IsFolderWithoutSlash(string relative) =>
        relative.Length > 1 && !relative.EndsWith("/", StringComparison.Ordinal) && Directory.Exists(MapPath(relative));

    /// <summary>
    /// Rewrites a folder's path to its default document, keeping the raw URL, as IIS does.
    /// </summary>
    string ApplyDefaultDocument(string relative)
    {
        if (!relative.EndsWith("/", StringComparison.Ordinal))
            return relative;

        var directory = MapPath(relative);
        if (directory == null)
            return relative;

        foreach (var document in application.Options.DefaultDocuments)
            if (File.Exists(Path.Combine(directory, document)))
                return relative + document;

        return relative;
    }

    /// <summary>
    /// Maps a canonical path to its physical path in the application's folder, or <c>null</c> if it names nothing
    /// there: no probe of the file system leaves the folder, and a path that maps to nothing goes to ASP.NET as it
    /// is, which answers it.
    /// </summary>
    string? MapPath(string relative)
    {
        var segments = relative.Split(['/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
            if (segment.IndexOfAny(InvalidFileNameChars) >= 0)
                return null;

        try
        {
            // joined, not Path.Combine, which takes a rooted second path as it is
            var physical = Path.GetFullPath(application.PhysicalPath + string.Join("\\", segments));
            return (physical + "\\").StartsWith(application.PhysicalPath, StringComparison.OrdinalIgnoreCase) ? physical : null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Redirects to <paramref name="path"/> with a trailing slash, as IIS does for a folder's URL, so the folder's
    /// pages' relative links resolve.
    /// </summary>
    static void RedirectToFolder(HttpContext context, PathString path) =>
        Redirect(context, new PathString(path.Value + "/"), StatusCodes.Status301MovedPermanently);

    /// <summary>
    /// Redirects a request whose path is not canonical to <paramref name="path"/>, the canonical one: with 301 for
    /// <c>GET</c> and <c>HEAD</c>, and with 308, which keeps the method and the body, for any other method.
    /// </summary>
    static void RedirectToCanonical(HttpContext context, PathString path)
    {
        // a client may follow a 301 with GET, whatever the method was
        var method = context.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
            Redirect(context, path, StatusCodes.Status301MovedPermanently);
        else
            Redirect(context, path, StatusCodes.Status308PermanentRedirect);
    }

    /// <summary>
    /// Redirects to <paramref name="path"/>, with the request's query.
    /// </summary>
    static void Redirect(HttpContext context, PathString path, int statusCode)
    {
        // escaped: a header is ASCII, and a '#', '?' or '%' from the decoded path would change the URL's meaning (the
        // one escape Kestrel leaves, %2F, decodes back to the same path either way)
        var location = new PathString(path.Value!.Replace("%", "%25")).ToUriComponent() + context.Request.QueryString.ToUriComponent();

        // never a URL that names another host
        if (location.StartsWith("//", StringComparison.Ordinal) || location.StartsWith("/\\", StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.StatusCode = statusCode;
        context.Response.Headers["Location"] = location;
    }

    static string Combine(string virtualPath, string relative) => virtualPath == "/" ? relative : virtualPath + relative;

}
