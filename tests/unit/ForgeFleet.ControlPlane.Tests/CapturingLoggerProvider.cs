using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Records every formatted log line the host emits, so a test can assert a credential never reached a log. It
/// formats through the real formatter rather than the message template alone, because a leaked token in an
/// argument would not appear in the template. ADR-0039.
/// </summary>
public sealed class CapturingLoggerProvider(Action<string> sink) : ILoggerProvider
{
    private readonly ConcurrentDictionary<string, CapturingLogger> _loggers = new(StringComparer.Ordinal);

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, category => new CapturingLogger(category, sink));

    public void Dispose()
    {
        _loggers.Clear();
    }

    private sealed class CapturingLogger(string category, Action<string> sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            sink($"{category} [{logLevel}] {formatter(state, exception)} {exception}");
        }
    }
}
