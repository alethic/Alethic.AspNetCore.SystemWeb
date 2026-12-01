using System;
using System.IO;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Huygens.Sample
{

    /// <summary>
    /// Serves the classic ASP.NET site in <c>site</c> from Kestrel. The Huygens part, <c>AddSystemWeb</c> and
    /// <c>MapSystemWeb</c>, is the same on both targets; the host around it is each target's own.
    /// </summary>
    static class Program
    {

        static void Main(string[] args)
        {
            var site = Path.Combine(AppContext.BaseDirectory, "site");

#if NET
            // .NET 10: Kestrel 10, with the .NET Framework runtime loaded beside .NET 10 to run System.Web
            var builder = WebApplication.CreateBuilder(args);
            builder.Services.AddSystemWeb();

            var app = builder.Build();
            app.MapSystemWeb("/", site);
            app.Run();
#else
            // .NET Framework 4.8: Kestrel 2.3, with System.Web in this process's own runtime
            new WebHostBuilder()
                .UseKestrel()
                .UseUrls(args.Length > 0 ? args[0] : "http://localhost:5000")
                .ConfigureLogging(logging => logging.AddConsole())
                .ConfigureServices(services => services.AddSystemWeb())
                .Configure(app => app.MapSystemWeb("/", site))
                .Build()
                .Run();
#endif
        }

    }

}
