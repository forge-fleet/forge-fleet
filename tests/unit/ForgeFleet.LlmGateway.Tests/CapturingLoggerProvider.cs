using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace ForgeFleet.LlmGateway.Tests;

/// <summary>
/// Keeps every message the host logs, so a test can assert a prompt or a credential never reached
/// one. Without a sink like this the "no secret in a log" rule holds only because nothing logs, and
/// a future <c>LogDebug("{Body}", …)</c> would pass every other test in the suite.
/// SPEC LLM-05, §17 SEC-06.
/// </summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _messages = new();

    public IReadOnlyCollection<string> Messages => _messages;

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _messages);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(string category, ConcurrentQueue<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            // Include the exception text: a provider error message can carry the request it failed on.
            messages.Enqueue($"{category} {formatter(state, exception)} {exception}");
    }
}
