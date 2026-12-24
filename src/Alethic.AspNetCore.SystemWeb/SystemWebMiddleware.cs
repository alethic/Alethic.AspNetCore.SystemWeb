using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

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

    readonly SystemWebApplication application;
    readonly HostSlot? warming;
    readonly string mapping;
    readonly CancellationToken stopping;

    /// <param name="application">The application, whose logs have the requests' lines.</param>
    /// <param name="warming">
    /// The AppDomain to hand the requests to, for the host's own, with which it warms up, rather than the one serving the
    /// application.
    /// </param>
    /// <param name="mapping">
    /// The path that is mapped here, or <c>null</c> for the application's own root, where the host's own requests come.
    /// </param>
    /// <param name="stopping">Cancelled once the host stops.</param>
    public SystemWebMiddleware(SystemWebApplication application, HostSlot? warming = null, string? mapping = null, CancellationToken stopping = default)
    {
        this.application = application;
        this.warming = warming;
        this.mapping = mapping ?? application.VirtualPath;
        this.stopping = stopping;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // the path within the application in the form IIS would hand ASP.NET, as HTTP.sys makes a URL canonical before
        // IIS serves it. It is served here, in the branch of the pipeline that took the request: Map, and any middleware
        // before this, saw the path as Kestrel decoded it
        var target = GetTarget(context);
        var relative = Canonicalize(DecodeSlashes(context.Request.Path.Value ?? "", target));
        var rawUrl = GetRawUrl(target);

        // the path the browser has the application at, in canonical form too, without its slash at the end, if it has one.
        // Middleware may have set it to anything: ASP.NET Core's forwarded-headers middleware takes //example.com from a
        // proxy's X-Forwarded-Prefix, which as the application's prefix would name another host
        var pathBase = Canonicalize(context.Request.PathBase.Value ?? "")?.TrimEnd('/');
        if (relative == null || rawUrl == null || pathBase == null)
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
        if (application.Name != null || !string.Equals(pathBase, application.VirtualPath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            prefix = pathBase == "" ? "/" : Escape(pathBase);
            rawUrl = MoveToOwnRoot(rawUrl, pathBase, relative);
        }

        var path = Combine(application.VirtualPath, ApplyDefaultDocument(relative));
        var log = application.Logs.Requests;

        // the host's values for the request, before anything of it is held, so that what a function throws comes out of
        // here with nothing to undo. The host's own requests, with which an AppDomain warms up, carry none
        var values = warming == null ? application.WriteRequestValues(context) : null;
        RequestBody? body;
        var waited = false;
        try
        {
            var starting = RequestBody.StartAsync(context, application.Options.UploadReadAheadSize, log);
            waited = !starting.IsCompleted;
            body = await starting;
        }
        catch (Exception e) when (!IsGivenUp(context, e))
        {
            // ASP.NET never gets the request
            RefuseBody(context, e);
            return;
        }

        var readOn = false;
        SafeHandle? token = null;
        try
        {
            (var buffer, var length, token) = RequestWriter.Write(context, path, body, rawUrl, prefix, values);
            var state = new RequestState(context, log, body);
            var response = new ResponseWriter(state);
            var writing = response.WriteAsync();

            // ASP.NET's side copies the request out before it returns, and has a handle of its own to the account's token
            var outcome = await DispatchAsync(state, buffer, length, waited);
            ArrayPool<byte>.Shared.Return(buffer);
            Release(ref token);
            if (outcome != 1)
            {
                // never accepted, so nothing will call back with this request's ID
                state.Chunks.Writer.TryComplete();
                await writing;
                state.Free();
                context.Response.StatusCode = outcome == 0 ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status500InternalServerError;
                return;
            }

            // ASP.NET may finish after ProcessRequest returns; the end of the request completes the response
            await writing;
            state.Free();
            application.OnFailed(state);
            response.ThrowIfCut();
            readOn = body is { IsLeft: true } && await response.TryCompleteAsync();
        }
        finally
        {
            Release(ref token);
            if (body != null)
                await body.EndAsync(readOn, stopping);
        }
    }

    /// <summary>
    /// Lets go of the handle <see cref="RequestWriter.Write"/> held on to, if it hasn't been let go of yet.
    /// </summary>
    static void Release(ref SafeHandle? handle)
    {
        handle?.DangerousRelease();
        handle = null;
    }

    /// <summary>
    /// Whether reading a request's body failed as the request was given up, which on .NET 10 is the server's to answer, or
    /// what gave it up: Kestrel 10 says at Debug that a client has gone, and a request timeout answers 504. Kestrel 2.3
    /// logs whatever leaves the application as an error, a client's leaving too.
    /// </summary>
    static bool IsGivenUp(HttpContext context, Exception e) =>
#if NET
        e is OperationCanceledException && context.RequestAborted.IsCancellationRequested;
#else
        false;
#endif

    /// <summary>
    /// Answers a request whose body could not be read before ASP.NET got it with the status that says why: the server's own,
    /// which it also answers, and then closes the connection; 400 for a client that has gone, which hears nothing; or 500.
    /// </summary>
    void RefuseBody(HttpContext context, Exception e)
    {
        var status = RequestBody.StatusOf(e);
        if (status == StatusCodes.Status500InternalServerError)
            application.Logs.Requests.BodyReadAheadFailed(e, RequestState.PathOf(context));
        else
            application.Logs.Requests.BodyRefused(e, RequestState.PathOf(context), status);

        if (!context.Response.HasStarted)
            context.Response.StatusCode = status;
    }

    /// <summary>
    /// Hands the request to the AppDomain serving the application, or the one that warms up, in which ASP.NET runs it until an
    /// asynchronous one first awaits: on one of <see cref="ApplicationThreads"/>, or with
    /// <see cref="SystemWebThreads.ThreadPool"/> on the thread that calls this: the server's, or, for a warm-up, one of the
    /// pool's. Unless the request has <paramref name="waited"/> for something already, its body say, or does here: what follows
    /// an <c>await</c> that waited may run on whatever thread ended the wait, so then on one of the pool's. Returns 1 accepted,
    /// 0 refused (the application has stopped, every AppDomain tried was going, there was none to call yet, or an attempt to
    /// create one failed moments ago), -1 failed (creating an AppDomain, or the call).
    /// </summary>
    async ValueTask<int> DispatchAsync(RequestState state, byte[] buffer, int length, bool waited)
    {
        var onPool = application.Threads == SystemWebThreads.ThreadPool;
        Exception? failure = null;
        for (var attempts = 0; attempts < MaxAttempts;)
        {
            HostSlot? slot;
            try
            {
                var finding = warming != null ? new ValueTask<HostSlot?>(warming) : application.GetHostAsync();
                waited |= !finding.IsCompleted;
                slot = await finding;
            }
            catch (Exception e)
            {
                // GetHostAsync has logged why; no AppDomain has seen this request's ID, so the caller can free it
                state.Log.NoAppDomain(e, state.Path);
                return -1;
            }

            if (slot == null)
                return 0;

            var thread = slot.TakeThreadAsync(state.Context.RequestAborted);
            var waits = !thread.IsCompleted;
            waited |= waits;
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
                // after a wait, this may run on whatever thread ended it, an I/O thread of the server's, say, which the page
                // would then hold. With ThreadPool the request calls from a thread of the pool's instead, once it has the
                // request in its queue, and only then counts as in ASP.NET
                var yielded = onPool && waited && failure == null;
                if (yielded)
                    await Task.Yield();

                // or as its turn came
                if ((waits || yielded) && state.Context.RequestAborted.IsCancellationRequested)
                    return 0;

                // here rather than on a dedicated thread, which an application may abort
                if (!slot.TryEnter())
                    continue;

                try
                {
                    // an attempt after one that failed goes to a new dedicated thread, whatever the application's Threads
                    var result = onPool && failure == null ? Call(slot, buffer, length, state) : await CallOnDedicatedThreadAsync(slot, buffer, length, state, failure != null);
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
                {
                    state.Log.CallFailedAfterTaken(e, application.VirtualPath, state.Path);
                    return 1;
                }

                // each, as a later attempt may end in 503 rather than in the failure's being logged
                failure = e;
                if (attempts < MaxAttempts)
                    state.Log.CallFailed(e, application.VirtualPath, state.Path);
            }
            finally
            {
                slot.ReturnThread();
            }
        }

        if (failure == null)
            return 0;

        state.Log.NotHandedOver(failure, state.Path, application.VirtualPath, application.PhysicalPath);
        return -1;
    }

    /// <summary>
    /// Calls into the AppDomain on one of <see cref="ApplicationThreads"/>: a new one if <paramref name="onNewThread"/>, rather
    /// than one an application's code has run on.
    /// </summary>
    Task<int> CallOnDedicatedThreadAsync(HostSlot slot, byte[] buffer, int length, RequestState state, bool onNewThread) => ApplicationThreads.RunAsync(() => Call(slot, buffer, length, state), onNewThread);

    /// <summary>
    /// Calls into the AppDomain, on the thread that is to run the request there. For the tests, it compares that thread before
    /// and after: see <see cref="ThreadSnapshot.CompareEveryCall"/>.
    /// </summary>
    unsafe int Call(HostSlot slot, byte[] buffer, int length, RequestState state)
    {
        var before = ThreadSnapshot.TakeForCall();
        try
        {
            fixed (byte* p = buffer)
                return warming == null ? slot.ProcessRequest(p, length, state.Id) : slot.WarmUp(p, length, state.Id);
        }
        finally
        {
            if (before?.ChangesIn(ThreadSnapshot.Take()) is { } changes)
                application.Logs.Threads.ThreadChanged(application.VirtualPath, state.Path, changes);
        }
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
    /// <paramref name="pathBase"/>, canonical too, as a proxy in front of the application would. The URL may begin with
    /// only the end of that path, <see cref="mapping"/> at least, as what a proxy in front of the host has taken off is in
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
