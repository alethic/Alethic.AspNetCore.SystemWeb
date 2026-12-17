using System;
using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Keeps what a host logs, at the levels it logs, as <c>Level category: message</c> lines, so a test can look for an
/// error it must not cause.
/// </summary>
public sealed class LogCapture : ILoggerProvider
{

    readonly ConcurrentQueue<string> entries = new ConcurrentQueue<string>();

    /// <summary>
    /// The entries so far.
    /// </summary>
    public string[] Entries => entries.ToArray();

    public ILogger CreateLogger(string categoryName) => new Logger(entries, categoryName);

    public void Dispose()
    {

    }

    sealed class Logger : ILogger
    {

        readonly ConcurrentQueue<string> entries;
        readonly string category;

        public Logger(ConcurrentQueue<string> entries, string category)
        {
            this.entries = entries;
            this.category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Enqueue($"{logLevel} {category}: {formatter(state, exception)}");

    }

}
