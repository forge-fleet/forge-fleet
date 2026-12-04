using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Holds two concurrent worker registrations at the same point, after each has read "no row" and
/// before either writes it. Without that the two can serialize and the second simply sees the
/// winner's row, which tests the ordinary refresh path instead of the duplicate-insert recovery.
/// Only a save that adds a <see cref="WorkerRecord"/> is held.
/// </summary>
public sealed class WorkerRegistrationRaceBarrier(int participants) : SaveChangesInterceptor
{
    private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(30);
    private readonly Barrier _barrier = new(participants);

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (AdmitsWorker(eventData.Context))
        {
            // Both callers reach this line only after their own read, so neither can have seen the
            // other's insert. The database then decides which one loses on the primary key.
            _barrier.SignalAndWait(ReleaseTimeout, cancellationToken);
        }

        return ValueTask.FromResult(result);
    }

    private static bool AdmitsWorker(DbContext? context) =>
        context?.ChangeTracker.Entries<WorkerRecord>().Any(e => e.State == EntityState.Added) == true;
}
