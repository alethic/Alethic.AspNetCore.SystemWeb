using System;
using System.Linq;

using Alethic.AspNetCore.SystemWeb;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.AspNetCore.Builder;

/// <summary>
/// Maps classic ASP.NET (System.Web) applications onto the request pipeline.
/// </summary>
public static class SystemWebApplicationBuilderExtensions
{

    /// <summary>
    /// The key, among a pipeline's properties, of the paths mapped on it.
    /// </summary>
    const string MappingsKey = "Alethic.AspNetCore.SystemWeb.Mappings";

    /// <summary>
    /// Serves the classic ASP.NET application in <paramref name="physicalPath"/> at <paramref name="virtualPath"/>.
    /// Every request under the path goes to ASP.NET, which answers it, 404s included, so nothing added to the pipeline
    /// after this sees one: map a nested path before its parent, and <c>/</c> last. A mapping under one made before it
    /// on the same pipeline is refused, and so is any on a branch made after <c>/</c> was mapped. A branch can't tell
    /// whether its paths lie below its parent's, as under <c>Map</c>, or not, as under <c>MapWhen</c>, so it is not
    /// checked against its parent's other mappings: make it before its parent maps a path it also serves. A request's
    /// path below <paramref name="virtualPath"/> is made canonical, as HTTP.sys makes a URL before IIS serves it, and
    /// the request is served at the canonical path: a backslash and <c>%2F</c> separate segments, empty and <c>.</c>
    /// segments go, and <c>..</c> takes the segment before it, or gets 400 above the application, as does a URL with
    /// more than 256 slashes. <c>RawUrl</c> is the canonical URL too. Middleware that runs before this sees the path as
    /// Kestrel decoded it, not in canonical form, so a check on paths there must allow for that. On .NET 10, a
    /// <c>WebApplication</c> runs its endpoints after its middleware, so those under the path, and with <c>/</c> all of
    /// them, answer only if <c>UseRouting</c> and <c>UseEndpoints</c> come before this.
    /// </summary>
    /// <param name="app">The pipeline. <c>AddSystemWeb</c> must have been called on its services.</param>
    /// <param name="virtualPath">The application's virtual path: <c>/</c> for the root, or for example <c>/legacy</c>.</param>
    /// <param name="physicalPath">
    /// The application's folder: where its <c>web.config</c> and <c>bin</c> folder are. A relative path is resolved
    /// against the process's current directory, not the content root, and a Windows service's is <c>System32</c>: pass
    /// an absolute path, such as <c>Path.Combine(AppContext.BaseDirectory, "site")</c>.
    /// </param>
    /// <param name="configure">Further options, if any.</param>
    /// <returns><paramref name="app"/>.</returns>
    public static IApplicationBuilder MapSystemWeb(this IApplicationBuilder app, PathString virtualPath, string physicalPath, Action<SystemWebApplicationOptions>? configure = null) => Map(app, virtualPath, physicalPath, configure, integrated: false);

#if !NET

    /// <summary>
    /// Serves a classic ASP.NET application at <paramref name="virtualPath"/> as <see cref="MapSystemWeb"/> does, but in
    /// the host's own AppDomain, rather than in an external one that ASP.NET creates for it: the process has one
    /// AppDomain, and never recycles. The host's folder is the application's <c>bin</c>, so its code may be compiled into
    /// the host, and <paramref name="physicalPath"/> has only its pages, files and <c>web.config</c>, which
    /// <c>ConfigurationManager</c> reads from then on. ASP.NET doesn't watch those: replace its pages and
    /// <c>web.config</c> while the process is stopped. Static files are served as they are. The application must be the
    /// only classic ASP.NET application of its process, and starts in it once. Should it end all the same, by calling
    /// <c>HttpRuntime.UnloadAppDomain()</c> say, or because ASP.NET finds at its first request that it can't initialize it,
    /// the host is stopped, as nothing could start it again.
    /// </summary>
    /// <param name="app">The pipeline. <c>AddSystemWeb</c> must have been called on its services.</param>
    /// <param name="virtualPath">The application's virtual path: <c>/</c> for the root, or for example <c>/legacy</c>.</param>
    /// <param name="physicalPath">
    /// The folder of the application's pages and <c>web.config</c>, as an absolute path, such as
    /// <c>Path.Combine(AppContext.BaseDirectory, "site")</c>. Not one with the host's own folder in it, which would be
    /// served.
    /// </param>
    /// <param name="configure">Further options, if any.</param>
    /// <returns><paramref name="app"/>.</returns>
    public static IApplicationBuilder MapIntegratedSystemWeb(this IApplicationBuilder app, PathString virtualPath, string physicalPath, Action<SystemWebApplicationOptions>? configure = null) => Map(app, virtualPath, physicalPath, configure, integrated: true);

#endif

    static IApplicationBuilder Map(IApplicationBuilder app, PathString virtualPath, string physicalPath, Action<SystemWebApplicationOptions>? configure, bool integrated)
    {
        if (app == null)
            throw new ArgumentNullException(nameof(app));

        var path = virtualPath.HasValue ? virtualPath.Value! : "/";
        if (!path.StartsWith("/", StringComparison.Ordinal) || (path.Length > 1 && path.EndsWith("/", StringComparison.Ordinal)))
            throw new ArgumentException("The virtual path must start with '/' and, unless it is '/', not end with one.", nameof(virtualPath));

        var runtime = app.ApplicationServices.GetService<SystemWebRuntime>()
            ?? throw new InvalidOperationException("Call services.AddSystemWeb() before mapping a classic ASP.NET application.");

        // ASP.NET Core tries mappings in order, and each takes every request under its path. A branch's paths may lie
        // below its parent's, as under Map, so of the mappings its parent had when the branch was made, only / counts:
        // nothing added after / gets a request.
        var mapped = app.Properties.TryGetValue(MappingsKey, out var value) ? value as Mappings : null;
        var own = mapped != null && ReferenceEquals(mapped.Pipeline, app);
        foreach (var earlier in mapped?.Paths ?? Array.Empty<string>())
        {
            var under = path.Equals(earlier, StringComparison.OrdinalIgnoreCase) || path.StartsWith(earlier + "/", StringComparison.OrdinalIgnoreCase);
            if (earlier == "/" || (own && under))
                throw new InvalidOperationException($"No request could reach the classic ASP.NET application at {path}: the one at {earlier}, mapped before it, takes every request under {earlier}. Map each path once, a nested path before its parent, and / last.");
        }

        var options = new SystemWebApplicationOptions() { PhysicalPath = physicalPath };
        configure?.Invoke(options);

        // once configure has run, as it may set the path
        if (string.IsNullOrWhiteSpace(options.PhysicalPath))
            throw new ArgumentException("The application's physical path is required.", nameof(physicalPath));

        var application = runtime.AddApplication(path, options, integrated);
        var middleware = new SystemWebMiddleware(application, app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("Alethic.AspNetCore.SystemWeb"));

        if (path == "/")
            app.Run(middleware.InvokeAsync);
        else
            app.Map(virtualPath, branch => branch.Run(middleware.InvokeAsync));

        // a new array, as a branch made before may have copied the properties, and with them the old one
        app.Properties[MappingsKey] = new Mappings(app, own ? mapped!.Paths.Append(path).ToArray() : new[] { path });

        return app;
    }

    /// <summary>
    /// The virtual paths mapped on one pipeline, in order. They are kept among its properties, which a branch reads as
    /// its parent's until it sets its own, so they say which pipeline they belong to.
    /// </summary>
    sealed class Mappings
    {

        public Mappings(IApplicationBuilder pipeline, string[] paths)
        {
            Pipeline = pipeline;
            Paths = paths;
        }

        public IApplicationBuilder Pipeline { get; }

        public string[] Paths { get; }

    }

}
