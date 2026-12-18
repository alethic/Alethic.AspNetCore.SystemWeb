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
    /// more than 256 slashes. Where the path as sent has a <c>%25</c>, or a <c>%</c> that begins no escape, a <c>%2F</c>
    /// stays as it is, and ASP.NET refuses the path unless the application's <c>requestPathInvalidCharacters</c> lets it
    /// through. <c>RawUrl</c> is the canonical URL too. Middleware that runs before this sees the path as
    /// Kestrel decoded it, not in canonical form, so a check on paths there must allow for that. On .NET 10, a
    /// <c>WebApplication</c> runs its endpoints after its middleware, so those under the path, and with <c>/</c> all of
    /// them, answer only if <c>UseRouting</c> and <c>UseEndpoints</c> come before this.
    /// </summary>
    /// <param name="app">
    /// The pipeline. <c>AddSystemWeb</c> or <c>AddSystemWebApplication</c> must have been called on its services.
    /// </param>
    /// <param name="virtualPath">
    /// The application's virtual path: <c>/</c> for the root, or for example <c>/legacy</c>. ASP.NET makes the application's
    /// URLs from it, so it should be all of the path the browser has the application at. Where it isn't, under an outer
    /// <c>Map</c> say, requests come to the application as <see cref="MapSystemWebApplication"/> says.
    /// </param>
    /// <param name="physicalPath">
    /// The application's folder: where its <c>web.config</c> and <c>bin</c> folder are. A relative path is resolved
    /// against the process's current directory, not the content root, and a Windows service's is <c>System32</c>: pass
    /// an absolute path, such as <c>Path.Combine(AppContext.BaseDirectory, "site")</c>.
    /// </param>
    /// <param name="configure">Further options, if any.</param>
    /// <returns><paramref name="app"/>.</returns>
    public static IApplicationBuilder MapSystemWeb(this IApplicationBuilder app, PathString virtualPath, string physicalPath, Action<SystemWebApplicationOptions>? configure = null) => Map(app, new SystemWebRegistration(null, virtualPath, physicalPath, configure, integrated: false));

    /// <summary>
    /// Serves the classic ASP.NET application that <c>AddSystemWebApplication</c> has registered as <paramref name="name"/> at
    /// <paramref name="path"/>, which may be any, whatever the application's own root. Mapped at several, it is still one
    /// application, with one AppDomain, session state and cache; the first of its mappings starts it. What
    /// <see cref="MapSystemWeb"/> says of the order of mappings, and of paths that aren't canonical, goes for this too.
    /// <para>
    /// Each request comes to the application as from a proxy in front of it: at its own root, <c>RawUrl</c> included, with
    /// the path the browser has the application at in <c>X-Forwarded-Prefix</c>, such as <c>/apps/shop</c>, or <c>/</c>; and
    /// the request's client address, host and scheme in <c>X-Forwarded-For</c>, <c>X-Forwarded-Host</c> and
    /// <c>X-Forwarded-Proto</c>. All four are the host's own, in place of any that came with the request. ASP.NET doesn't
    /// read them, and makes its URLs from the application's own root. So where that isn't <paramref name="path"/>, the
    /// application must see to its redirects itself, as behind any proxy, and to its links unless they are relative.
    /// </para>
    /// <para>
    /// A host that is behind a proxy itself should first take over what that proxy's headers say, with
    /// <c>UseForwardedHeaders</c>, as the application's are made from the request as it is here.
    /// </para>
    /// </summary>
    /// <param name="app">The pipeline.</param>
    /// <param name="path">
    /// Where to serve the application: <c>/</c>, which an empty path is too, or for example <c>/apps/shop</c>.
    /// </param>
    /// <param name="name">The name the application is registered under.</param>
    /// <returns><paramref name="app"/>.</returns>
    public static IApplicationBuilder MapSystemWebApplication(this IApplicationBuilder app, PathString path, string name) => Map(app, SystemWebRegistration.ToVirtualPath(path, nameof(path)), _ => GetApplication(app.ApplicationServices, name));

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
    /// <param name="app">
    /// The pipeline. <c>AddSystemWeb</c> or <c>AddSystemWebApplication</c> must have been called on its services.
    /// </param>
    /// <param name="virtualPath">The application's virtual path: <c>/</c> for the root, or for example <c>/legacy</c>.</param>
    /// <param name="physicalPath">
    /// The folder of the application's pages and <c>web.config</c>, as an absolute path, such as
    /// <c>Path.Combine(AppContext.BaseDirectory, "site")</c>. Not one with the host's own folder in it, which would be
    /// served.
    /// </param>
    /// <param name="configure">Further options, if any.</param>
    /// <returns><paramref name="app"/>.</returns>
    public static IApplicationBuilder MapIntegratedSystemWeb(this IApplicationBuilder app, PathString virtualPath, string physicalPath, Action<SystemWebApplicationOptions>? configure = null) => Map(app, new SystemWebRegistration(null, virtualPath, physicalPath, configure, integrated: true));

#endif

    /// <summary>
    /// Adds an application, and maps it at its own root.
    /// </summary>
    static IApplicationBuilder Map(IApplicationBuilder app, SystemWebRegistration registration) => Map(app, registration.VirtualPath, runtime => runtime.AddApplication(registration));

    /// <summary>
    /// The application registered as <paramref name="name"/>, which the host's services start the first time a mapping
    /// asks for it, and give every mapping after that.
    /// </summary>
    static SystemWebApplication GetApplication(IServiceProvider services, string name)
    {
        // a null key would ask for a service without one
        var application = name == null ? null : services.GetKeyedService<SystemWebApplication>(name);
        return application ?? throw new InvalidOperationException($"No classic ASP.NET application is registered as \"{name}\". Call services.AddSystemWebApplication before mapping it.");
    }

    /// <summary>
    /// Maps the application that <paramref name="getApplication"/> returns, which it calls only for a mapping that requests
    /// can reach.
    /// </summary>
    static IApplicationBuilder Map(IApplicationBuilder app, string path, Func<SystemWebRuntime, SystemWebApplication> getApplication)
    {
        if (app == null)
            throw new ArgumentNullException(nameof(app));

        var runtime = app.ApplicationServices.GetService<SystemWebRuntime>()
            ?? throw new InvalidOperationException("Call services.AddSystemWeb(), or services.AddSystemWebApplication(), before mapping a classic ASP.NET application.");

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

        var middleware = new SystemWebMiddleware(getApplication(runtime), app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("Alethic.AspNetCore.SystemWeb"), mapping: path, stopping: runtime.Stopping);

        // a PathString made here, as one made of the string on the way to Map would have its escapes decoded
        if (path == "/")
            app.Run(middleware.InvokeAsync);
        else
            app.Map(new PathString(path), branch => branch.Run(middleware.InvokeAsync));

        // a new array, as a branch made before may have copied the properties, and with them the old one
        app.Properties[MappingsKey] = new Mappings(app, own ? mapped!.Paths.Append(path).ToArray() : new[] { path });

        return app;
    }

    /// <summary>
    /// The paths mapped on one pipeline, in order. They are kept among its properties, which a branch reads as its
    /// parent's until it sets its own, so they say which pipeline they belong to.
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
