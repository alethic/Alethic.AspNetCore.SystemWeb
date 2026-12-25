using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.HttpSys;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;

#if NET
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Extensions.Hosting;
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
    /// Has the host keep the library's lines from Debug up, and ASP.NET Core's from Information; and write to the console, if
    /// it is to, the library's from Information, and ASP.NET Core's from Warning, which leaves out its two lines a request.
    /// </summary>
    static void AddLogging(ILoggingBuilder logging, LogCapture log)
    {
        logging.AddProvider(log);
        logging.AddFilter<LogCapture>("Alethic.AspNetCore.SystemWeb", LogLevel.Debug);
        if (LogToConsole)
        {
            logging.AddConsole();
            logging.AddFilter<ConsoleLoggerProvider>("Alethic.AspNetCore.SystemWeb", LogLevel.Information);
            logging.AddFilter<ConsoleLoggerProvider>("Microsoft.AspNetCore", LogLevel.Warning);
        }
    }

    /// <summary>
    /// Copies the test site and serves it at <paramref name="virtualPath"/>, with the application's options as
    /// <paramref name="configure"/> leaves them, and the host's own shutdown timeout if one is given. With
    /// <paramref name="http2"/>, the server speaks only HTTP/2, without TLS, so a client must know that beforehand;
    /// Kestrel 2.3 on .NET Framework speaks only HTTP/1.x. What the host logs goes to <paramref name="log"/> if one is
    /// given, so that a test can read it after a failed start too.
    /// </summary>
    public static Task<SiteHost> StartAsync(string virtualPath = "/", Action<SystemWebApplicationOptions>? configure = null, TimeSpan? shutdownTimeout = null, bool http2 = false, LogCapture? log = null) =>
        StartAsync((app, site) => app.MapSystemWeb(virtualPath, site, configure), shutdownTimeout, http2, log);

    /// <summary>
    /// Copies the test site and serves what <paramref name="map"/> maps onto the pipeline, given the copy's path: on
    /// .NET 10 before the host starts, on .NET Framework as it starts. <paramref name="listen"/> says how the server listens,
    /// over TLS say. <paramref name="register"/>, given the copy's path too, registers applications to map, with no
    /// <c>AddSystemWeb</c> before it, and <paramref name="addServices"/> adds what else the pipeline needs. With
    /// <paramref name="httpSys"/>, HTTP.sys serves instead of Kestrel, on a port of <c>localhost</c>, the only name that takes no
    /// administrator. The host is otherwise the same.
    /// </summary>
    public static async Task<SiteHost> StartAsync(Action<IApplicationBuilder, string> map, TimeSpan? shutdownTimeout = null, bool http2 = false, LogCapture? log = null, Action<ListenOptions>? listen = null, Action<IServiceCollection, string>? register = null, Action<IServiceCollection>? addServices = null, Action<HttpSysOptions>? httpSys = null)
    {
#if !NET
        if (http2)
            throw new PlatformNotSupportedException("Kestrel 2.3 speaks only HTTP/1.x.");
#endif

        var site = CopySite();
        log ??= new LogCapture();
        register ??= (services, _) => services.AddSystemWeb();
        Action<HttpSysOptions> configureHttpSys = options =>
        {
            options.UrlPrefixes.Add($"http://localhost:{FindPort()}/");
            httpSys!(options);
        };

#if NET
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        AddLogging(builder.Logging, log);
        if (http2)
            listen = options => options.Protocols = HttpProtocols.Http2;
        if (httpSys == null)
        {
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen ?? (_ => { })));
            builder.WebHost.UseQuic(); // which a slim builder leaves out
        }
        else
        {
            builder.WebHost.UseHttpSys(configureHttpSys);
        }

        if (shutdownTimeout is { } timeout)
            builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = timeout);
        register(builder.Services, site);
        addServices?.Invoke(builder.Services);
        var app = builder.Build();
        try
        {
            map(app, site);
            await app.StartAsync();
        }
        catch
        {
            // as Run does with a host that fails to start: it only disposes of it
            await app.DisposeAsync();
            Delete(site);
            throw;
        }

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new SiteHost(site, new Uri(address), log, app, () => app.StopAsync());
#else
        var builder = new WebHostBuilder()
            .ConfigureLogging(logging => AddLogging(logging, log))
            .UseSetting(WebHostDefaults.SuppressStatusMessagesKey, "true") // the log has a failed start; the console needn't
            .ConfigureServices(services => register(services, site))
            .Configure(app => map(app, site));
        if (httpSys == null)
            builder.UseKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, 0, listen ?? (_ => { }));

                // Kestrel 2.3 resets a connection it is to close if it can't see within 5 seconds that the response has gone
                // out, which it can't while the applications of other tests start and keep the thread pool waiting
                options.Limits.MinResponseDataRate = null;
            });
        else
            builder.UseHttpSys(configureHttpSys);
        if (shutdownTimeout is { } timeout)
            builder.UseShutdownTimeout(timeout);
        if (addServices != null)
            builder.ConfigureServices(addServices);

        IWebHost? host = null;
        try
        {
            // a failed build disposes the host itself; starting builds the pipeline, so maps the application
            host = builder.Build();
            await host.StartAsync();
        }
        catch
        {
            host?.Dispose();
            Delete(site);
            throw;
        }

        var address = host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First();
        return new SiteHost(site, new Uri(address), log, host, () => host.StopAsync());
#endif
    }

#if NET
    /// <summary>
    /// Copies the test site and serves it as <c>StartAsync</c> does, but from a host that <c>ConfigureWebHost</c> gives its
    /// pipeline, as it does one with a <c>Startup</c>: that maps the application only as it starts, after it has made its
    /// hosted services.
    /// </summary>
    public static async Task<SiteHost> StartGenericAsync(Action<SystemWebApplicationOptions>? configure = null)
    {
        var site = CopySite();
        var log = new LogCapture();
        var host = new HostBuilder()
            .ConfigureLogging(logging => AddLogging(logging, log))
            .ConfigureWebHost(web => web
                .UseKestrel(options => options.Listen(IPAddress.Loopback, 0))
                .ConfigureServices(services => services.AddSystemWeb())
                .Configure(app => app.MapSystemWeb("/", site, configure)))
            .Build();
        try
        {
            await host.StartAsync();
        }
        catch
        {
            host.Dispose();
            Delete(site);
            throw;
        }

        var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new SiteHost(site, new Uri(address), log, host, () => host.StopAsync());
    }
#endif

    /// <summary>
    /// Finds a port that is free, for HTTP.sys, which can't be asked to take any. It isn't one of those Windows gives whoever
    /// does ask for any, so nothing else gets it before HTTP.sys does.
    /// </summary>
    static int FindPort()
    {
        while (true)
        {
            var port = Interlocked.Increment(ref lastPort);
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.Start();
                return port;
            }
            catch (SocketException)
            {
                // somebody has it
            }
            finally
            {
                listener.Stop();
            }
        }
    }

    static int lastPort = new Random().Next(20_000, 40_000);

    /// <summary>
    /// Makes a fresh copy of the test site, for a test that maps more than the copy <c>StartAsync</c> makes; the test
    /// deletes it with <see cref="Delete"/> once the host has gone.
    /// </summary>
    public static string CopySite()
    {
        var site = Path.Combine(Path.GetTempPath(), "systemweb-tests", Guid.NewGuid().ToString("N"));
        Copy(Path.Combine(AppContext.BaseDirectory, "TestSite"), site);
        return site;
    }

    /// <summary>
    /// Has ASP.NET wait out file changes in a copy of the test site for <paramref name="seconds"/> before it takes an
    /// AppDomain it has decided to unload out of ApplicationManager's table, as httpRuntime's
    /// <c>waitChangeNotification</c> (for another change, after each) and <c>maxWaitChangeNotification</c> (in all, after
    /// the first) say. For an application not yet started, so its first AppDomain has it.
    /// </summary>
    public static void WaitOutChanges(string site, int seconds)
    {
        const string Default = "<httpRuntime targetFramework=\"4.8\" />";

        var file = Path.Combine(site, "web.config");
        var config = File.ReadAllText(file);
        if (!config.Contains(Default))
            throw new InvalidOperationException($"The test site's web.config no longer has {Default}.");

        File.WriteAllText(file, config.Replace(Default, $"<httpRuntime targetFramework=\"4.8\" waitChangeNotification=\"{seconds}\" maxWaitChangeNotification=\"{seconds}\" />"));
    }

    static void Copy(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        foreach (var directory in Directory.GetDirectories(source))
            Copy(directory, Path.Combine(target, Path.GetFileName(directory)));
    }

    readonly IDisposable host;
    readonly Func<Task> stop;
    bool disposed;

    SiteHost(string sitePath, Uri address, LogCapture log, IDisposable host, Func<Task> stop)
    {
        SitePath = sitePath;
        Address = address;
        Log = log;
        this.host = host;
        this.stop = stop;
        Client = CreateClient();
    }

    /// <summary>
    /// The copy of the test site being served.
    /// </summary>
    public string SitePath { get; }

    /// <summary>
    /// What the host has logged.
    /// </summary>
    public LogCapture Log { get; }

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

    /// <summary>
    /// Has <see cref="RunAsync"/> stop the host, as Ctrl+C does, and waits for nothing.
    /// </summary>
    public void StopApplication()
    {
#if NET
        ((IHost)host).Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
#else
        ((IWebHost)host).Services.GetRequiredService<IApplicationLifetime>().StopApplication();
#endif
    }

    /// <summary>
    /// Waits until something stops the host, stops it too, and disposes of it: what <c>Run</c> does once the host has started.
    /// </summary>
    public async Task RunAsync()
    {
#if NET
        await ((IHost)host).WaitForShutdownAsync();
#else
        await ((IWebHost)host).WaitForShutdownAsync();
#endif
        await DisposeHostAsync();
    }

    /// <summary>
    /// Disposes of the host as it is, running if the test hasn't stopped it, and has <see cref="DisposeAsync"/> leave it alone:
    /// as <c>await using</c> does, or, <paramref name="synchronously"/>, as <c>using</c> does, the only way a web host on
    /// .NET Framework has.
    /// </summary>
    public ValueTask DisposeHostAsync(bool synchronously = false)
    {
        disposed = true;
        if (!synchronously && host is IAsyncDisposable asynchronous)
            return asynchronous.DisposeAsync();

        host.Dispose();
        return default;
    }

    /// <summary>
    /// Stops the host and disposes of it, unless the test has disposed of it, and has the test fail, once it has ended, if the
    /// host logged an error that the test did not <see cref="LogCapture.Expect"/>. What the host logged goes to the test's
    /// output, which a failed test shows.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        try
        {
            if (!disposed)
            {
                await stop();
                await DisposeHostAsync();
            }
        }
        finally
        {
            Delete(SitePath);
            Log.WriteToOutput();
        }

        FailOnUnexpectedErrorsAttribute.Report(Log.Unexpected);
    }

    /// <summary>
    /// Deletes a copy of the test site, if it can.
    /// </summary>
    public static void Delete(string site)
    {
        try
        {
            Directory.Delete(site, true);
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
