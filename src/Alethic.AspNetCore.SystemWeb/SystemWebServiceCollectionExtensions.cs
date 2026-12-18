using System;
using System.Linq;

using Alethic.AspNetCore.SystemWeb;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection.Extensions;

#if NET
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
#endif

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers classic ASP.NET hosting with a host's services.
/// </summary>
public static class SystemWebServiceCollectionExtensions
{

    /// <summary>
    /// Adds what <c>MapSystemWeb</c> needs to serve classic ASP.NET applications.
    /// </summary>
    public static IServiceCollection AddSystemWeb(this IServiceCollection services)
    {
        services.TryAddSingleton<SystemWebRuntime>();
#if NET
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<KestrelServerOptions>, Http2ConnectionWindow>());
#endif
        return services;
    }

    /// <summary>
    /// Registers the classic ASP.NET application in <paramref name="physicalPath"/> as <paramref name="name"/>, for
    /// <c>MapSystemWebApplication</c> to map, at one path or at several. Nothing starts until it does. Adds what
    /// <c>AddSystemWeb</c> does too. The application is a keyed service of the host's, under <paramref name="name"/>, so
    /// a host that has replaced the service provider needs one that supports keyed services.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="name">The name to map the application by, its own among the host's applications.</param>
    /// <param name="virtualPath">
    /// The application's own root, <c>/</c>, which an empty path is too, or for example <c>/shop</c>: what
    /// <c>Request.ApplicationPath</c> says, and what ASP.NET makes the application's URLs from, wherever the application is
    /// mapped.
    /// </param>
    /// <param name="physicalPath">
    /// The application's folder: where its <c>web.config</c> and <c>bin</c> folder are. A relative path is resolved
    /// against the process's current directory, not the content root, and a Windows service's is <c>System32</c>: pass
    /// an absolute path, such as <c>Path.Combine(AppContext.BaseDirectory, "site")</c>.
    /// </param>
    /// <param name="configure">Further options, if any.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddSystemWebApplication(this IServiceCollection services, string name, PathString virtualPath, string physicalPath, Action<SystemWebApplicationOptions>? configure = null) => Register(services, name, new SystemWebRegistration(name, virtualPath, physicalPath, configure, integrated: false));

#if !NET

    /// <summary>
    /// Registers a classic ASP.NET application as <see cref="AddSystemWebApplication"/> does, to run in the host's own
    /// AppDomain, as one that <c>MapIntegratedSystemWeb</c> maps: the only classic ASP.NET application of its process.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="name">The name to map the application by.</param>
    /// <param name="virtualPath">
    /// The application's own root, <c>/</c>, which an empty path is too, or for example <c>/shop</c>: what
    /// <c>Request.ApplicationPath</c> says, and what ASP.NET makes the application's URLs from, wherever the application is
    /// mapped.
    /// </param>
    /// <param name="physicalPath">
    /// The folder of the application's pages and <c>web.config</c>, as an absolute path, such as
    /// <c>Path.Combine(AppContext.BaseDirectory, "site")</c>. Not one with the host's own folder in it, which would be
    /// served.
    /// </param>
    /// <param name="configure">Further options, if any.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddIntegratedSystemWebApplication(this IServiceCollection services, string name, PathString virtualPath, string physicalPath, Action<SystemWebApplicationOptions>? configure = null) => Register(services, name, new SystemWebRegistration(name, virtualPath, physicalPath, configure, integrated: true));

#endif

    static IServiceCollection Register(IServiceCollection services, string name, SystemWebRegistration registration)
    {
        if (string.IsNullOrEmpty(name))
            throw new ArgumentException("The application's name is required.", nameof(name));

        // the service provider would take the last of two under one name without a word
        if (services.Any(s => s.IsKeyedService && s.ServiceType == typeof(SystemWebApplication) && Equals(s.ServiceKey, name)))
            throw new ArgumentException($"A classic ASP.NET application is registered as {name} already.", nameof(name));

        // made and started the first time a mapping asks for it, and the same one for every mapping after that
        return services.AddSystemWeb().AddKeyedSingleton<SystemWebApplication>(name, (provider, _) => provider.GetRequiredService<SystemWebRuntime>().AddApplication(registration));
    }

}
