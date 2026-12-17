using System;
using System.Collections.Concurrent;
using System.Linq;

using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Keeps what a host logs, at the levels it logs, as <c>Level category: message</c> lines, so a test can look for an
/// error it must not cause.
/// </summary>
public sealed class LogCapture : ILoggerProvider
{

    /// <summary>
    /// What every host of the process has logged.
    /// </summary>
    static readonly ConcurrentQueue<string> everyHosts = new ConcurrentQueue<string>();

    readonly ConcurrentQueue<string> entries = new ConcurrentQueue<string>();

    /// <summary>
    /// Logging an entry that contains this fails, once it is kept.
    /// </summary>
    public string? FailsOn { get; set; }

    /// <summary>
    /// The entries so far.
    /// </summary>
    public string[] Entries => entries.ToArray();

    /// <summary>
    /// The app ID of the application the host serves, as the host logged it when it started the application.
    /// </summary>
    public string AppId
    {
        get
        {
            const string Marker = " is ASP.NET application ";
            var entry = Entries.First(e => e.Contains(Marker));
            return entry.Substring(entry.IndexOf(Marker, StringComparison.Ordinal) + Marker.Length).TrimEnd('.');
        }
    }

    /// <summary>
    /// The entries about the AppDomains of the application with <paramref name="appId"/>, which are named after it. From
    /// every host's log: the .NET Framework side logs through the host started last, which, with tests running in parallel,
    /// need not be the host of the application an entry is about.
    /// </summary>
    public static string[] EntriesFor(string appId) => everyHosts.Where(entry => entry.Contains(appId + "-")).ToArray();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {

    }

    sealed class Logger : ILogger
    {

        readonly LogCapture capture;
        readonly string category;

        public Logger(LogCapture capture, string category)
        {
            this.capture = capture;
            this.category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var entry = $"{logLevel} {category}: {formatter(state, exception)}";
            capture.entries.Enqueue(entry);
            everyHosts.Enqueue(entry);
            if (capture.FailsOn is { } text && entry.Contains(text))
                throw new InvalidOperationException("The log is full.");
        }

    }

}
