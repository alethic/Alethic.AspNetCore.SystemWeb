using System;

using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb.Logging;

/// <summary>
/// A logger that throws nothing, whatever its providers do: Microsoft.Extensions.Logging writes to each and then rethrows
/// what any threw, as an <see cref="AggregateException"/>. The library logs on paths that go on whatever comes of the log,
/// and from callbacks that nothing may escape into native code.
/// </summary>
sealed class GuardedLogger : ILogger
{

    readonly ILogger inner;

    public GuardedLogger(ILogger inner)
    {
        this.inner = inner;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        try
        {
            return inner.BeginScope(state) is { } scope ? new Scope(scope) : null;
        }
        catch
        {
            return null;
        }
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        try
        {
            return inner.IsEnabled(logLevel);
        }
        catch
        {
            return false;
        }
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        try
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
        }
        catch
        {
            // a provider that throws: what was being done goes on all the same
        }
    }

    /// <summary>
    /// A provider's scope, which ends without throwing.
    /// </summary>
    sealed class Scope : IDisposable
    {

        readonly IDisposable inner;

        public Scope(IDisposable inner)
        {
            this.inner = inner;
        }

        public void Dispose()
        {
            try
            {
                inner.Dispose();
            }
            catch
            {
                // a provider that throws
            }
        }

    }

}
