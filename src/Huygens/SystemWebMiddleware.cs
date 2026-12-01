using System;
using System.Buffers;
using System.IO;
using System.Threading.Tasks;

using Huygens.Interop;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Huygens
{

    /// <summary>
    /// Terminal middleware for one classic ASP.NET application: hands each request to ASP.NET in the .NET Framework
    /// runtime, in this process, and writes what comes back to the server.
    /// </summary>
    sealed class SystemWebMiddleware
    {

        const int MaxAttempts = 3;

        readonly SystemWebApplication application;
        readonly ILogger logger;

        public SystemWebMiddleware(SystemWebApplication application, ILogger logger)
        {
            this.application = application;
            this.logger = logger;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            // the path within the application; Map has moved its own segment into PathBase
            var relative = context.Request.Path.HasValue ? context.Request.Path.Value! : "/";

            if (IsHidden(relative))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (IsFolderWithoutSlash(relative))
            {
                // as IIS does: a folder's URL ends with a slash, so its pages' relative links resolve
                context.Response.StatusCode = StatusCodes.Status301MovedPermanently;
                context.Response.Headers["Location"] = context.Request.PathBase.Add(context.Request.Path).Value + "/" + context.Request.QueryString.Value;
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
        /// or every AppDomain tried was going), -1 failed. ASP.NET runs the synchronous part of the request on this
        /// thread.
        /// </summary>
        unsafe int Dispatch(RequestState state, byte[] buffer, int length)
        {
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                var slot = application.GetHost();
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
        /// Writes ASP.NET's flushes to the response as they arrive, until the end of the request. Keeps draining after a
        /// write fails, so ASP.NET never waits on a full queue.
        /// </summary>
        async Task PumpAsync(RequestState state)
        {
            var context = state.Context;
            var response = context.Response;
            var broken = false;

            while (await state.Chunks.Reader.WaitToReadAsync())
            {
                while (state.Chunks.Reader.TryRead(out var chunk))
                {
                    try
                    {
                        if (broken)
                            continue;

                        if (chunk.StatusCode != 0)
                        {
                            response.StatusCode = chunk.StatusCode;
                            if (chunk.Reason is { Length: > 0 } reason)
                                context.Features.Get<IHttpResponseFeature>()!.ReasonPhrase = reason;

                            // name\0value\0 pairs, split on \0, so a trailing empty element; Append, as ASP.NET sends
                            // one Set-Cookie per cookie
                            var headers = chunk.Headers!;
                            for (var i = 0; i + 1 < headers.Length; i += 2)
                                response.Headers.Append(headers[i], headers[i + 1]);
                        }

                        if (chunk.Body is { } body)
                            await response.Body.WriteAsync(body, 0, chunk.BodyLength);

                        if (!chunk.End)
                            await response.Body.FlushAsync();
                    }
                    catch (Exception e)
                    {
                        broken = true;
                        logger.LogDebug(e, "Writing the response to {Path} failed.", context.Request.Path);
                    }
                    finally
                    {
                        if (chunk.Body is { } body)
                            ArrayPool<byte>.Shared.Return(body);
                    }
                }
            }
        }

        bool IsHidden(string relative)
        {
            foreach (var segment in relative.Split(['/'], StringSplitOptions.RemoveEmptyEntries))
                foreach (var hidden in application.Options.HiddenSegments)
                    if (string.Equals(segment, hidden, StringComparison.OrdinalIgnoreCase))
                        return true;

            return false;
        }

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
            foreach (var document in application.Options.DefaultDocuments)
                if (File.Exists(Path.Combine(directory, document)))
                    return relative + document;

            return relative;
        }

        string MapPath(string relative) => Path.Combine(application.PhysicalPath, relative.TrimStart('/').Replace('/', '\\'));

        static string Combine(string virtualPath, string relative) => virtualPath == "/" ? relative : virtualPath + relative;

    }

}
