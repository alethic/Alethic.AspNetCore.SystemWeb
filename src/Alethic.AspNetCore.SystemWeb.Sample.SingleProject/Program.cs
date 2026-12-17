using System;
using System.IO;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb.Sample.SingleProject;

/// <summary>
/// A classic ASP.NET application that is its own host: the code of its pages is compiled into this executable, and
/// <c>site</c> has only the pages and <c>web.config</c>. It runs in the process's one AppDomain, and never recycles.
/// </summary>
static class Program
{

    static void Main(string[] args)
    {
        var site = Path.Combine(AppContext.BaseDirectory, "site");

        new WebHostBuilder()
            .UseKestrel()
            .UseUrls(args.Length > 0 ? args[0] : "http://localhost:5000")
            .ConfigureLogging(logging => logging.AddConsole())
            .ConfigureServices(services => services.AddSystemWeb())
            .Configure(app => app.MapIntegratedSystemWeb("/", site))
            .Build()
            .Run();
    }

}
