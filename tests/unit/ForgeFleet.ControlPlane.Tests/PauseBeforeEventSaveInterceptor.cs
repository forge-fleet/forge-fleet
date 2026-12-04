using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Pauses a save that is adding a <see cref="AgentEventRecord"/> until the test says it may proceed.
/// That gives the test the one window a database interleaving needs: the writer has already read the
/// next per-run sequence, but has not yet inserted it, so a competing writer can take that number
/// first. Used to reproduce a lease claim losing the sequence to a command submission.
/// SPEC §16.11, ADR-0023.
/// </summary>
public sealed class PauseBeforeEventSaveInterceptor : SaveChangesInterceptor
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the paused save has reached the interceptor.</summary>
    public Task Reached => _reached.Task;

    /// <summary>Lets the paused save continue.</summary>
    public void Resume() => _resume.TrySetResult();

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (AddsEvent(eventData.Context))
        {
            _reached.TrySetResult();
            await _resume.Task.WaitAsync(Timeout, cancellationToken);
        }

        return result;
    }

    private static bool AddsEvent(DbContext? context) =>
        context?.ChangeTracker.Entries<AgentEventRecord>().Any(e => e.State == EntityState.Added) == true;
}
