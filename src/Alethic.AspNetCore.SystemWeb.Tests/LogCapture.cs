using System;
using System.Collections.Concurrent;
using System.Linq;

using Alethic.AspNetCore.SystemWeb.Logging;

using Microsoft.Extensions.Logging;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Keeps what a host logs, at the levels it logs, as <c>Level category: message</c> lines, with the exception after the
/// message as a console has it, so a test can look for an error it must not cause.
/// </summary>
public sealed class LogCapture : ILoggerProvider
{

    /// <summary>
    /// The category of what the .NET Framework side logs, which goes through the host started last.
    /// </summary>
    const string FrameworkCategory = "Alethic.AspNetCore.SystemWeb.Shim";

    /// <summary>
    /// The most entries <see cref="WriteToOutput"/> writes, the last.
    /// </summary>
    const int MostWritten = 1000;

    /// <summary>
    /// What every host of the process has logged.
    /// </summary>
    static readonly ConcurrentQueue<string> everyHosts = new ConcurrentQueue<string>();

    readonly ConcurrentQueue<string> entries = new ConcurrentQueue<string>();
    readonly ConcurrentQueue<string> expected = new ConcurrentQueue<string>();

    /// <summary>
    /// Logging an entry that contains this fails, once it is kept.
    /// </summary>
    public string? FailsOn { get; set; }

    /// <summary>
    /// The entries so far.
    /// </summary>
    public string[] Entries => entries.ToArray();

    /// <summary>
    /// The app ID of the application the host serves, as the host logged it when it started the application: the first, if
    /// it serves several.
    /// </summary>
    public string AppId => AppIds.First();

    /// <summary>
    /// The app IDs of the applications the host serves, as it logged them when it started each.
    /// </summary>
    public string[] AppIds
    {
        get
        {
            const string Marker = " is ASP.NET application ";
            return Entries.Where(e => e.Contains(Marker)).Select(e => e.Substring(e.IndexOf(Marker, StringComparison.Ordinal) + Marker.Length).TrimEnd('.')).ToArray();
        }
    }

    /// <summary>
    /// The entries about the AppDomains of the application with <paramref name="appId"/>, which are named after it. From
    /// every host's log: the .NET Framework side logs through the host started last, which, with tests running in parallel,
    /// need not be the host of the application an entry is about.
    /// </summary>
    public static string[] EntriesFor(string appId) => everyHosts.Where(entry => entry.Contains(appId + "-")).ToArray();

    /// <summary>
    /// What every host of the process has logged that contains <paramref name="text"/>: for a line that the host started last
    /// may have, and that names no AppDomain.
    /// </summary>
    public static string[] EntriesOfEveryHost(string text) => everyHosts.Where(entry => entry.Contains(text)).ToArray();

    /// <summary>
    /// Has <see cref="Unexpected"/> leave out the errors that contain <paramref name="text"/>, which the test causes.
    /// </summary>
    public LogCapture Expect(string text)
    {
        expected.Enqueue(text);
        return this;
    }

    /// <summary>
    /// The errors, and worse, that the host has logged and no <see cref="Expect"/> covers: its own lines, and those of the
    /// .NET Framework side about its applications' AppDomains, whichever host they went to.
    /// </summary>
    public string[] Unexpected
    {
        get
        {
            var own = Entries.Where(e => CategoryOf(e) != FrameworkCategory);
            var framework = AppIds.SelectMany(EntriesFor).Where(e => CategoryOf(e) == FrameworkCategory);
            return own.Concat(framework).Distinct().Where(e => e.StartsWith("Error ", StringComparison.Ordinal) || e.StartsWith("Critical ", StringComparison.Ordinal)).Where(e => !expected.Any(e.Contains)).ToArray();
        }
    }

    static string CategoryOf(string entry)
    {
        var start = entry.IndexOf(' ') + 1;
        var end = entry.IndexOf(": ", start, StringComparison.Ordinal);
        return start > 0 && end > start ? entry.Substring(start, end - start) : "";
    }

    /// <summary>
    /// Writes what the host logged to the output of the test that runs, which a failed test shows; but for ASP.NET Core's two
    /// lines a request, the start and the end of it, of which the log would have little else.
    /// </summary>
    public void WriteToOutput()
    {
        if (TestContext.Current.TestOutputHelper is not { } output)
            return;

        var written = Entries.Where(e => !e.StartsWith("Information Microsoft.AspNetCore.Hosting.Diagnostics: ", StringComparison.Ordinal)).ToArray();
        if (written.Length > MostWritten)
            output.WriteLine($"... the first {written.Length - MostWritten} of the log's {written.Length} lines are left out ...");

        foreach (var entry in written.Skip(Math.Max(0, written.Length - MostWritten)))
            output.WriteLine(entry);
    }

    /// <summary>
    /// A log of requests' lines that writes here, for a test of what writes to one.
    /// </summary>
    internal RequestLog Requests => new RequestLog(CreateLogger(RequestLog.Category));

    /// <summary>
    /// A host's logs that write here, for a test of what writes to them without a host.
    /// </summary>
    internal SystemWebLogs CreateLogs() => new SystemWebLogs(new LoggerFactory(new[] { this }));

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
            var message = formatter(state, exception);
            var entry = exception == null ? $"{logLevel} {category}: {message}" : $"{logLevel} {category}: {message} {exception}";
            capture.entries.Enqueue(entry);
            everyHosts.Enqueue(entry);
            if (capture.FailsOn is { } text && entry.Contains(text))
                throw new InvalidOperationException("The log is full.");
        }

    }

}
