using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Pauses a save that is writing a <see cref="WorkerRecord"/> until the test says it may proceed.
/// That gives the one window a lost-update race needs: the registration has already read the row and
/// decided what to write, but has not written it, so a platform verdict can land in between. Used to
/// prove the registration's read-modify-write takes the row lock. ADR-0025.
/// </summary>
public sealed class PauseBeforeWorkerSaveInterceptor : SaveChangesInterceptor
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
        if (AddsOrUpdatesWorker(eventData.Context))
        {
            _reached.TrySetResult();
            await _resume.Task.WaitAsync(Timeout, cancellationToken);
        }

        return result;
    }

    private static bool AddsOrUpdatesWorker(DbContext? context) =>
        context?.ChangeTracker.Entries<WorkerRecord>()
            .Any(e => e.State is EntityState.Added or EntityState.Modified) == true;
}
