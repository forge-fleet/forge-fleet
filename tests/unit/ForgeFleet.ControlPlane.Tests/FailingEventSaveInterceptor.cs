using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Fails the save that is adding an <see cref="AgentEventRecord"/> with a non-retryable
/// <see cref="DbUpdateException"/>. Used to prove the allowed audit row joins the handler's transaction:
/// the command and its audit row are staged in the first save and the event in the second, so a failure
/// at the second rolls the audit row back with everything else. LC-08, ADR-0023.
/// </summary>
public sealed class FailingEventSaveInterceptor : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (AddsEvent(eventData.Context))
        {
            throw new DbUpdateException("forced failure while saving an event row", new InvalidOperationException("forced"));
        }

        return ValueTask.FromResult(result);
    }

    private static bool AddsEvent(DbContext? context) =>
        context?.ChangeTracker.Entries<AgentEventRecord>().Any(e => e.State == EntityState.Added) == true;
}
