using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Pauses the event-page query before PostgreSQL executes it, so a test can commit a retention sweep in
/// the window between the page read and the marker read. That is the interleaving that would otherwise
/// return an empty page with <c>historyExpired: false</c>. SPEC §12.3, ADR-0042.
/// </summary>
public sealed class PauseBeforeEventReadInterceptor : DbCommandInterceptor
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the event-page query is about to run.</summary>
    public Task Reached => _reached.Task;

    /// <summary>Lets the paused query execute.</summary>
    public void Resume() => _resume.TrySetResult();

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (command.CommandText.Contains("agent_events", StringComparison.Ordinal))
        {
            _reached.TrySetResult();
            await _resume.Task.WaitAsync(Timeout, cancellationToken);
        }

        return result;
    }
}
