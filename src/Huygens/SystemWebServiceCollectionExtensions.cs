using Huygens;

using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection
{

    /// <summary>
    /// Registers Huygens with a host's services.
    /// </summary>
    public static class SystemWebServiceCollectionExtensions
    {

        /// <summary>
        /// Adds what <c>MapSystemWeb</c> needs to serve classic ASP.NET applications.
        /// </summary>
        public static IServiceCollection AddSystemWeb(this IServiceCollection services)
        {
            services.TryAddSingleton<SystemWebRuntime>();
            return services;
        }

    }

}
