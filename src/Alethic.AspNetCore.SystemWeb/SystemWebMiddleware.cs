using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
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
    /// The most slashes HTTP.sys takes in a path it has made canonical: it refuses one with more with 400. ASP.NET looks
    /// for the configuration of every folder on a path, and takes minutes over a few thousand.
    /// </summary>
    const int MaxSlashes = 256;

    /// <summary>
    /// A percent sign in a raw path that Kestrel keeps as one, so that a <c>2F</c> decoded after it makes a <c>%2F</c>: an
    /// escaped one, or one that begins no escape.
    /// </summary>
    static readonly Regex PercentSign = new Regex("%(25|(?![0-9A-Fa-f]{2}))", RegexOptions.CultureInvariant);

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
    readonly HostSlot? warming;
    readonly string mapping;

    /// <param name="application">The application.</param>
    /// <param name="logger">Where to log.</param>
    /// <param name="warming">
    /// The AppDomain to hand the requests to, for the host's own, with which it warms up, rather than the one serving the
    /// application.
    /// </param>
    /// <param name="mapping">
    /// The path that is mapped here, or <c>null</c> for the application's own root, where the host's own requests come.
    /// </param>
    public SystemWebMiddleware(SystemWebApplication application, ILogger logger, HostSlot? warming = null, string? mapping = null)
    {
        this.application = application;
        this.logger = logger;
        this.warming = warming;
        this.mapping = mapping ?? application.VirtualPath;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // the path within the application in the form IIS would hand ASP.NET, as HTTP.sys makes a URL canonical before
        // IIS serves it. It is served here, in the branch of the pipeline that took the request: Map, and any middleware
        // before this, saw the path as Kestrel decoded it
        var target = GetTarget(context);
        var relative = Canonicalize(DecodeSlashes(context.Request.Path.Value ?? "", target));
        var rawUrl = GetRawUrl(target);
        if (relative == null || rawUrl == null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // the application's own URL without its slash: Map has moved all of /legacy into PathBase
        if (!context.Request.Path.HasValue && context.Request.PathBase.HasValue)
        {
            RedirectToFolder(context, context.Request.PathBase);
            return;
        }

        if (IsHidden(relative))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (IsFolderWithoutSlash(relative))
        {
            if (warming == null)
            {
                RedirectToFolder(context, context.Request.PathBase.Add(new PathString(relative)));
                return;
            }

            // as a client would then ask for it
            relative += "/";
            rawUrl = rawUrl.Insert(rawUrl.Split('?')[0].Length, "/");
        }

        // ASP.NET has the application at its own root, whatever path the browser has it at. Where that is another, and always
        // for an application that may be mapped anywhere, the request goes there as from a proxy
        string? prefix = null;
        var pathBase = (context.Request.PathBase.Value ?? "").TrimEnd('/');
        if (application.Name != null || !string.Equals(pathBase, application.VirtualPath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            prefix = pathBase == "" ? "/" : Escape(pathBase);
            rawUrl = MoveToOwnRoot(rawUrl, pathBase, relative);
        }

        var path = Combine(application.VirtualPath, ApplyDefaultDocument(relative));
        var (buffer, length) = await RequestWriter.WriteAsync(context, path, rawUrl, prefix);
        try
        {
            var state = new RequestState(context);
            var pump = PumpAsync(state);

            var outcome = await DispatchAsync(state, buffer, length);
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
    /// Hands the request to the AppDomain serving the application, or the one that warms up, in which ASP.NET runs it on one of
    /// <see cref="ApplicationThreads"/>, until an asynchronous one first awaits. Returns 1 accepted, 0 refused (the
    /// application has stopped, every AppDomain tried was going, there was none to call yet, or an attempt to create one
    /// failed moments ago), -1 failed (creating an AppDomain, or the call).
    /// </summary>
    async ValueTask<int> DispatchAsync(RequestState state, byte[] buffer, int length)
    {
        Exception? failure = null;
        for (var attempts = 0; attempts < MaxAttempts;)
        {
            HostSlot? slot;
            try
            {
                slot = warming ?? await application.GetHostAsync();
            }
            catch (Exception e)
            {
                // GetHostAsync has logged why; no AppDomain has seen this request's ID, so the caller can free it
                logger.LogDebug(e, "No ASP.NET AppDomain for {Path}.", state.Context.Request.Path);
                return -1;
            }

            if (slot == null)
                return 0;

            var thread = slot.TakeThreadAsync(state.Context.RequestAborted);
            var waits = !thread.IsCompleted;
            if (waits)
            {
                application.OnThreadsTaken();

                // once the AppDomain is going, none would be of use, and there may be another. That was no attempt: the request
                // never got to this one
                if (await Task.WhenAny(thread, slot.Retired) != thread)
                {
                    if (warming != null)
                        return 0;

                    continue;
                }
            }

            // whoever sent it has given up meanwhile, or so many wait already that ASP.NET's own queue would refuse it
            if (!await thread)
            {
                if (!state.Context.RequestAborted.IsCancellationRequested)
                    application.OnQueueFull(slot.QueueLimit);

                return 0;
            }

            attempts++;
            try
            {
                // or as its turn came
                if (waits && state.Context.RequestAborted.IsCancellationRequested)
                    return 0;

                // here rather than on the thread that calls, which an application may abort
                if (!slot.TryEnter())
                    continue;

                try
                {
                    var result = await ApplicationThreads.RunAsync(() => Call(slot, buffer, length, state.Id), onNewThread: failure != null);
                    if (result != 0)
                        return result;

                    // ASP.NET is unloading this AppDomain: the next GetHostAsync creates another. Nothing does for one that
                    // warms up
                    slot.MarkRetired();
                }
                finally
                {
                    slot.Exit();
                }
            }
            catch (Exception e)
            {
                // there was no thread, or an application has aborted the one there was, once its last request had ended, and
                // this one got nowhere; or else that came as this one's call returned
                if (RequestWriter.IsTaken(buffer))
                    return 1;

                failure = e;
            }
            finally
            {
                slot.ReturnThread();
            }
        }

        if (failure == null)
            return 0;

        logger.LogError(failure, "A request could not be handed to the ASP.NET application for {VirtualPath}.", application.VirtualPath);
        return -1;
    }

    unsafe int Call(HostSlot slot, byte[] buffer, int length, long id)
    {
        fixed (byte* p = buffer)
            return warming == null ? slot.ProcessRequest(p, length, id) : slot.WarmUp(p, length, id);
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
    /// The URL as the client sent it, with nothing decoded. Kestrel keeps it; for a server that doesn't, and for the host's
    /// own requests, it is made from the request's path and query.
    /// </summary>
    static string GetTarget(HttpContext context)
    {
        var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        return string.IsNullOrEmpty(target) ? context.Request.PathBase.Add(context.Request.Path).ToUriComponent() + context.Request.QueryString.Value : target!;
    }

    /// <summary>
    /// Decodes one escape in a path, in upper or lower case.
    /// </summary>
    static string Decode(string path, string escape, string character) => path.Replace(escape, character).Replace(escape.ToLowerInvariant(), character);

    /// <summary>
    /// Decodes each <c>%2F</c> in a path to a slash, as HTTP.sys does, where Kestrel leaves it. Kestrel makes <c>%2F</c> of
    /// <c>%252F</c> and <c>%%32F</c> too, which are no slash, and only the URL as sent tells them apart. So where that has
    /// such a percent sign, the path stays as it is, and ASP.NET refuses it, unless the application's
    /// <c>requestPathInvalidCharacters</c> lets one through.
    /// </summary>
    static string DecodeSlashes(string path, string target) =>
        path.IndexOf("%2F", StringComparison.OrdinalIgnoreCase) < 0 || PercentSign.IsMatch(target.Split('?')[0]) ? path : Decode(path, "%2F", "/");

    /// <summary>
    /// Puts a path in the form HTTP.sys hands IIS. Kestrel decodes <c>%5C</c> to a backslash and resolves dot segments
    /// only between slashes, so here a backslash separates segments as a slash does, empty and <c>.</c> segments go, and
    /// each <c>..</c> takes the segment before it. A path that ends in a separator or a dot segment ends in a slash.
    /// Returns <c>null</c> for a path to refuse: one whose <c>..</c> would climb above its start, or with more than
    /// <see cref="MaxSlashes"/> slashes.
    /// </summary>
    static string? Canonicalize(string path)
    {
        var segments = new List<string>();
        var slash = false;
        foreach (var segment in path.Split(['/', '\\']))
        {
            slash = segment is "" or "." or "..";
            if (!slash)
            {
                segments.Add(segment);
            }
            else if (segment == "..")
            {
                if (segments.Count == 0)
                    return null;

                segments.RemoveAt(segments.Count - 1);
            }
        }

        // one before each segment, and one at the end
        if (segments.Count + (slash ? 1 : 0) > MaxSlashes)
            return null;

        var canonical = "/" + string.Join("/", segments);
        return slash && segments.Count > 0 ? canonical + "/" : canonical;
    }

    /// <summary>
    /// The raw URL to give ASP.NET: the URL as sent, with its path made canonical, as under IIS. A page's relative
    /// redirects start from it, and a page may redirect to it, which would take the client to another host if it were
    /// <c>//example.com/..%5CPage.aspx</c>, as sent. It comes from the URL alone, as middleware may have rewritten the
    /// request's path since; where none has, it names the path that is served, so an application may check either.
    /// Returns <c>null</c> for a URL to refuse, as HTTP.sys does: one that climbs above the root, where Kestrel drops the
    /// <c>..</c>, or with too many slashes.
    /// </summary>
    static string? GetRawUrl(string target)
    {
        var path = target.Split('?')[0];
        var query = target.Substring(path.Length);

        // a client may also send a whole URL, as it does to a proxy: Kestrel takes the path that Uri finds in it, decoded
        if (target.StartsWith("http", StringComparison.Ordinal) && Uri.TryCreate(target, UriKind.Absolute, out var url))
            return Canonicalize(url.LocalPath) is { } local ? Escape(local) + query : null;

        path = Decode(Decode(path, "%2E", "."), "%5C", "\\");
        if (Canonicalize(DecodeSlashes(path, target)) == null)
            return null;

        return Canonicalize(DecodeSlashes(ResolveAsKestrel(path), target)) is { } canonical ? canonical + query : null;
    }

    /// <summary>
    /// Resolves a raw path's dot segments as Kestrel has resolved those of the request's path: only between slashes, where
    /// a <c>..</c> takes whatever stands before it, be it nothing, as in <c>/a//..</c>, or <c>a\b</c>, which HTTP.sys takes
    /// for two segments. It has no effect at the root.
    /// </summary>
    static string ResolveAsKestrel(string path)
    {
        var kept = new List<string>();
        var segments = path.Split('/');
        for (var i = 1; i < segments.Length; i++)
        {
            if (segments[i] == ".." && kept.Count > 0)
                kept.RemoveAt(kept.Count - 1);

            if (segments[i] is not ("." or ".."))
                kept.Add(segments[i]);
            else if (i == segments.Length - 1)
                kept.Add("");
        }

        return "/" + string.Join("/", kept);
    }

    /// <summary>
    /// Puts the application's own root in a canonical raw URL, in place of the path the browser has the application at,
    /// <paramref name="pathBase"/>, as a proxy in front of the application would. The URL may begin with only the end of
    /// that path, <see cref="mapping"/> at least, as what a proxy in front of the host has taken off is in
    /// <paramref name="pathBase"/> alone. What follows is the request's path below the application,
    /// <paramref name="relative"/>, unless middleware has rewritten that.
    /// </summary>
    string MoveToOwnRoot(string rawUrl, string pathBase, string relative)
    {
        var path = rawUrl.Split('?')[0];
        var rest = -1;
        for (var i = 0; i <= path.Length; i++)
        {
            // it divides before one of its slashes, or at its end
            if (i < path.Length && path[i] != '/')
                continue;

            var start = Uri.UnescapeDataString(path.Substring(0, i));
            if (start.Length > pathBase.Length)
                break;

            if (!pathBase.EndsWith(start, StringComparison.OrdinalIgnoreCase))
                continue;

            if (Uri.UnescapeDataString(path.Substring(i)) == relative)
            {
                rest = i;
                break;
            }

            if (start.Length >= mapping.TrimEnd('/').Length)
                rest = i;
        }

        // rewritten from a path that isn't the application's: it has no other name there
        if (rest < 0)
            return rawUrl;

        var below = rawUrl.Substring(rest);
        return Combine(Escape(application.VirtualPath), below.StartsWith("/", StringComparison.Ordinal) ? below : "/" + below);
    }

    /// <summary>
    /// Whether a canonical path is below one of <see cref="SystemWebApplicationOptions.HiddenSegments"/>, or names one.
    /// </summary>
    internal bool IsHidden(string relative)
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
    /// Redirects to <paramref name="path"/>, which is canonical, with a trailing slash and the request's query, as IIS
    /// does for a folder's URL, so the folder's pages' relative links resolve.
    /// </summary>
    static void RedirectToFolder(HttpContext context, PathString path)
    {
        var location = Escape(path.Value + "/") + context.Request.QueryString.ToUriComponent();

        // never a URL that names another host
        if (location.StartsWith("//", StringComparison.Ordinal) || location.StartsWith("/\\", StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.StatusCode = StatusCodes.Status301MovedPermanently;
        context.Response.Headers["Location"] = location;
    }

    /// <summary>
    /// Escapes a decoded path for a URL or a header, which is ASCII: a <c>#</c>, <c>?</c> or <c>%</c> in it would change the
    /// URL's meaning. The one escape Kestrel leaves, <c>%2F</c>, decodes back to the same path either way.
    /// </summary>
    static string Escape(string path) => new PathString(path.Replace("%", "%25")).ToUriComponent();

    static string Combine(string virtualPath, string relative) => virtualPath == "/" ? relative : virtualPath + relative;

}
