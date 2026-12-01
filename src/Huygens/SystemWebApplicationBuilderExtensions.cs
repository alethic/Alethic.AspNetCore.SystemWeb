using System;

using Huygens;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.AspNetCore.Builder
{

    /// <summary>
    /// Maps classic ASP.NET (System.Web) applications onto the request pipeline.
    /// </summary>
    public static class SystemWebApplicationBuilderExtensions
    {

        /// <summary>
        /// Serves the classic ASP.NET application in <paramref name="physicalPath"/> at <paramref name="virtualPath"/>.
        /// Every request under the path goes to ASP.NET, which answers it, 404s included.
        /// </summary>
        /// <param name="app">The pipeline. <c>AddSystemWeb</c> must have been called on its services.</param>
        /// <param name="virtualPath">The application's virtual path: <c>/</c> for the root, or for example <c>/legacy</c>.</param>
        /// <param name="physicalPath">The application's folder: where its <c>web.config</c> and <c>bin</c> folder are.</param>
        /// <param name="configure">Further options, if any.</param>
        /// <returns><paramref name="app"/>.</returns>
        public static IApplicationBuilder MapSystemWeb(this IApplicationBuilder app, PathString virtualPath, string physicalPath, Action<SystemWebApplicationOptions>? configure = null)
        {
            if (app == null)
                throw new ArgumentNullException(nameof(app));

            var path = virtualPath.HasValue ? virtualPath.Value! : "/";
            if (!path.StartsWith("/", StringComparison.Ordinal) || (path.Length > 1 && path.EndsWith("/", StringComparison.Ordinal)))
                throw new ArgumentException("The virtual path must start with '/' and, unless it is '/', not end with one.", nameof(virtualPath));

            var runtime = app.ApplicationServices.GetService<SystemWebRuntime>()
                ?? throw new InvalidOperationException("Call services.AddSystemWeb() before mapping a classic ASP.NET application.");

            var options = new SystemWebApplicationOptions() { PhysicalPath = physicalPath };
            configure?.Invoke(options);

            var application = runtime.AddApplication(path, options);
            var middleware = new SystemWebMiddleware(application, app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("Huygens"));

            if (path == "/")
                app.Run(middleware.InvokeAsync);
            else
                app.Map(virtualPath, branch => branch.Run(middleware.InvokeAsync));

            return app;
        }

    }

}
