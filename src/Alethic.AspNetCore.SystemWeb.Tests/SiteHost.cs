using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

#if NET
using Microsoft.AspNetCore.Hosting.Server;
#endif

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// A copy of the test site, served by Kestrel through Alethic.AspNetCore.SystemWeb on a free loopback port: through a
/// <c>WebApplication</c> on .NET 10, through a <c>WebHostBuilder</c> on .NET Framework.
/// </summary>
public sealed class SiteHost : IAsyncDisposable
{

    /// <summary>
    /// Set <c>SYSTEMWEB_TEST_LOG=1</c> to see the library's log, the .NET Framework side's included, on the console.
    /// </summary>
    static readonly bool LogToConsole = Environment.GetEnvironmentVariable("SYSTEMWEB_TEST_LOG") == "1";

    /// <summary>
    /// Copies the test site and serves it at <paramref name="virtualPath"/>.
    /// </summary>
    public static async Task<SiteHost> StartAsync(string virtualPath = "/")
    {
        var site = Path.Combine(Path.GetTempPath(), "systemweb-tests", Guid.NewGuid().ToString("N"));
        Copy(Path.Combine(AppContext.BaseDirectory, "TestSite"), site);

#if NET
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        if (LogToConsole)
            builder.Logging.AddConsole();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSystemWeb();
        var app = builder.Build();
        app.MapSystemWeb(virtualPath, site);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new SiteHost(site, new Uri(address), () => app.StopAsync(), () => app.DisposeAsync());
#else
        var host = new WebHostBuilder()
            .ConfigureLogging(logging =>
            {
                if (LogToConsole)
                    logging.AddConsole();
            })
            .UseKestrel(options => options.Listen(IPAddress.Loopback, 0))
            .ConfigureServices(services => services.AddSystemWeb())
            .Configure(app => app.MapSystemWeb(virtualPath, site))
            .Build();
        await host.StartAsync();
        var address = host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First();
        return new SiteHost(site, new Uri(address), () => host.StopAsync(), () => { host.Dispose(); return default; });
#endif
    }

    static void Copy(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        foreach (var directory in Directory.GetDirectories(source))
            Copy(directory, Path.Combine(target, Path.GetFileName(directory)));
    }

    readonly Func<Task> stop;
    readonly Func<ValueTask> dispose;

    SiteHost(string sitePath, Uri address, Func<Task> stop, Func<ValueTask> dispose)
    {
        SitePath = sitePath;
        Address = address;
        this.stop = stop;
        this.dispose = dispose;
        Client = CreateClient();
    }

    /// <summary>
    /// The copy of the test site being served.
    /// </summary>
    public string SitePath { get; }

    /// <summary>
    /// The server's address.
    /// </summary>
    public Uri Address { get; }

    /// <summary>
    /// A client that neither follows redirects nor keeps cookies.
    /// </summary>
    public HttpClient Client { get; }

    /// <summary>
    /// Creates a client for the server.
    /// </summary>
    public HttpClient CreateClient(bool cookies = false, bool redirects = false)
    {
        var handler = new HttpClientHandler() { UseCookies = cookies, AllowAutoRedirect = redirects };
        if (cookies)
            handler.CookieContainer = new CookieContainer();

        return new HttpClient(handler) { BaseAddress = Address, Timeout = TimeSpan.FromSeconds(60) };
    }

    /// <summary>
    /// Stops the host, which unloads the site's AppDomain once its requests are done.
    /// </summary>
    public Task StopAsync() => stop();

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await stop();
        await dispose();

        try
        {
            Directory.Delete(SitePath, true);
        }
        catch (IOException)
        {
            // ASP.NET's file watchers may still hold the folder for a moment; it's in the temporary directory
        }
        catch (UnauthorizedAccessException)
        {

        }
    }

}
