using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Fails the save that is adding a <see cref="TaskRevisionRecord"/>. Used to prove the task allow joins the
/// transaction that writes the revision: a save that never lands must roll the audit row back with it, so
/// no row may claim a permission for a change that did not happen. LC-08, ADR-0034.
/// </summary>
public sealed class FailingTaskRevisionSaveInterceptor : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (AddsRevision(eventData.Context))
        {
            throw new DbUpdateException("forced failure while saving a task revision", new InvalidOperationException("forced"));
        }

        return ValueTask.FromResult(result);
    }

    private static bool AddsRevision(DbContext? context) =>
        context?.ChangeTracker.Entries<TaskRevisionRecord>().Any(e => e.State == EntityState.Added) == true;
}
