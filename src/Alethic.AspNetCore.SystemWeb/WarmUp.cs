using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// The requests a new AppDomain of an application answers before it takes over from the last one:
/// <see cref="SystemWebApplicationOptions.WarmUpUrls"/>.
/// </summary>
sealed class WarmUp
{

    /// <summary>
    /// As crawlers name themselves: ASP.NET takes a browser it doesn't know for one without scripts and styles, and its
    /// controls then render themselves as for no client in use.
    /// </summary>
    const string UserAgent = "Mozilla/5.0 (compatible; Alethic.AspNetCore.SystemWeb-WarmUp)";

    readonly SystemWebApplication application;
    readonly ILogger logger;
    readonly Uri[] urls;

    /// <summary>
    /// Throws if one of <paramref name="urls"/> is no URL of the application's.
    /// </summary>
    public WarmUp(SystemWebApplication application, IEnumerable<string> urls, ILogger logger)
    {
        this.application = application;
        this.logger = logger;
        this.urls = urls.Select(Parse).ToArray();
    }

    /// <summary>
    /// The application's virtual path as a request's <c>PathBase</c>, which is empty for the root.
    /// </summary>
    PathString PathBase => application.VirtualPath == "/" ? PathString.Empty : new PathString(application.VirtualPath);

    Uri Parse(string url)
    {
        // a path is one within the application, which its '..' may still leave
        var whole = url != null && url.StartsWith("/", StringComparison.Ordinal) ? "http://localhost" + PathBase.ToUriComponent() + url : url;
        if (Uri.TryCreate(whole, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.Port > 0 && PathString.FromUriComponent(uri).StartsWithSegments(PathBase, out var path) && !new SystemWebMiddleware(application, logger).IsHidden(path.Value ?? ""))
        {
            // the log has the URL each time, and nothing is done with a password, so it has no place in either
            if (uri.UserInfo != "")
                throw new ArgumentException($"The classic ASP.NET application at {application.VirtualPath} can't warm up with a URL that names a user: its requests carry no credentials.", nameof(SystemWebApplicationOptions.WarmUpUrls));

            return uri;
        }

        throw new ArgumentException($"The classic ASP.NET application at {application.VirtualPath} can't warm up with {url}: that is neither a path, which starts with '/', nor an http or https URL of the application's, or is below one of its HiddenSegments.", nameof(SystemWebApplicationOptions.WarmUpUrls));
    }

    /// <summary>
    /// Sends the requests to an AppDomain, one after the other, and returns <c>null</c>; or stops at the first that is
    /// answered with a status of 500 or above, and returns what came of it.
    /// </summary>
    public async Task<string?> RunAsync(HostSlot slot)
    {
        var middleware = new SystemWebMiddleware(application, logger, slot);
        foreach (var url in urls)
        {
            var stopwatch = Stopwatch.StartNew();
            var context = CreateContext(url);
            await middleware.InvokeAsync(context);

            var status = context.Response.StatusCode;
            try
            {
                logger.LogInformation("The new ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} answered {Url} with {Status} in {Elapsed} ms.", application.VirtualPath, application.PhysicalPath, url, status, stopwatch.ElapsedMilliseconds);
            }
            catch
            {
                // a logger that throws: the status decides, and nothing else
            }

            if (status >= 500)
                return $"It answered {url} with {status}. The log has the error, if ASP.NET reported one.";
        }

        return null;
    }

    /// <summary>
    /// A request as a browser on this computer would send it, and a response that goes nowhere.
    /// </summary>
    HttpContext CreateContext(Uri url)
    {
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = url.Port;

        // until ASP.NET has answered
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;

        PathString.FromUriComponent(url).StartsWithSegments(PathBase, out var path);
        var request = context.Request;
        request.Method = HttpMethods.Get;
        request.Protocol = "HTTP/1.1";
        request.Scheme = url.Scheme;
        request.Host = url.IsDefaultPort ? new HostString(url.Host) : new HostString(url.Host, url.Port);
        request.PathBase = PathBase;
        request.Path = path.HasValue ? path : new PathString("/");
        request.QueryString = QueryString.FromUriComponent(url);
        request.Headers["User-Agent"] = UserAgent;
        request.Headers["Accept"] = "*/*";

        // which every browser sends, so an application may count on them
        request.Headers["Accept-Language"] = "en";
        request.Headers["Accept-Encoding"] = "gzip, deflate";
        return context;
    }

}
