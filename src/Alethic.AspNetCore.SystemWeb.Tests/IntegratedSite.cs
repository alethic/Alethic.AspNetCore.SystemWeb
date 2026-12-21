using System;
using System.Linq;
using System.Net;
using System.Runtime.Remoting.Messaging;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What a <see cref="IntegratedSiteProcess"/> runs: one integrated application, served by Kestrel on a free loopback port, until its
/// input ends or the host stops. It says on its output where it listens, what it logs, and how it ended.
/// </summary>
static class IntegratedSite
{

    public const string Command = "--serve-integrated";
    public const string Lazy = "--lazy";
    public const string External = "--external";
    public const string Twice = "--twice";
    public const string Registered = "--registered";
    public const string UseConfiguration = "--use-configuration";
    public const string Listening = "LISTENING ";
    public const string Failed = "FAILED ";
    public const string Stopped = "STOPPED";

    public static async Task<int> ServeAsync(string[] args)
    {
        // what a .NET Framework host may well have done by the time it maps the application
        if (args.Contains(UseConfiguration))
            Say("CONFIGURATION " + System.Configuration.ConfigurationManager.AppSettings["Greeting"]);

        void Map(IApplicationBuilder app)
        {
            // for what runs in this request's context, as IHttpContextAccessor and Activity.Current have theirs
            app.Use((context, next) =>
            {
                CallContext.LogicalSetData("host", context.Request.Path.Value);
                return next();
            });

            if (args.Contains(Registered))
            {
                app.MapSystemWebApplication("/shop", "site").MapSystemWebApplication("/tenants/blue", "site");
                return;
            }

            if (args.Contains(Twice))
                app.MapIntegratedSystemWeb("/first", args[0]);

            if (args.Contains(External) || args.Contains(Twice))
                app.MapSystemWeb("/", args[0]);
            else
                app.MapIntegratedSystemWeb("/", args[0], options => options.StartImmediately = !args.Contains(Lazy));
        }

        try
        {
            using var host = new WebHostBuilder()
                .ConfigureLogging(logging => logging.AddProvider(new Provider()))
                .UseKestrel(options => options.Listen(IPAddress.Loopback, 0))
                .UseSetting(WebHostDefaults.SuppressStatusMessagesKey, "true")
                .ConfigureServices(services =>
                {
                    if (args.Contains(Registered))
                        services.AddIntegratedSystemWebApplication("site", "/shop", args[0]);
                    else
                        services.AddSystemWeb();
                })
                .Configure(Map)
                .Build();
            await host.StartAsync();
            var addresses = host.ServerFeatures.Get<IServerAddressesFeature>()!;
            var lifetime = host.Services.GetRequiredService<IApplicationLifetime>();
            new Thread(() =>
            {
                while (Console.In.ReadLine() != null)
                {

                }

                lifetime.StopApplication();
            })
            { IsBackground = true }.Start();

            Say(Listening + addresses.Addresses.First());

            var stopping = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lifetime.ApplicationStopping.Register(() => stopping.TrySetResult(true));
            await stopping.Task;
            await host.StopAsync();
            Say(Stopped);
            return 0;
        }
        catch (Exception e)
        {
            Say(Failed + e.Message);
            return 1;
        }
    }

    static void Say(string line)
    {
        lock (typeof(IntegratedSite))
        {
            Console.Out.WriteLine(line.Replace("\r", "").Replace("\n", " | "));
            Console.Out.Flush();
        }
    }

    sealed class Provider : ILoggerProvider, ILogger
    {

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        // with the exception after the message, as a console has it
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Say(exception == null ? $"{logLevel}: {formatter(state, exception)}" : $"{logLevel}: {formatter(state, exception)} {exception}");

        public void Dispose()
        {

        }

    }

}
