using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Holds the first two command saves at the same point so both transactions have read the run
/// before either writes it. Without that, two racing requests can serialize and the second would
/// simply see the winner's committed version, which tests the ordinary conflict path instead of
/// the lost-write recovery. Only a save that adds a <see cref="CommandRecord"/> is held, so seeding
/// a run through the same context is unaffected.
/// </summary>
public sealed class CommandSaveRaceBarrier(int participants) : SaveChangesInterceptor
{
    private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(30);
    private readonly Barrier _barrier = new(participants);

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (AdmitsCommand(eventData.Context))
        {
            // Both callers reach this line only after their own read, so neither can have seen the
            // other's write. Then they may proceed, and the database decides which one lost.
            _barrier.SignalAndWait(ReleaseTimeout, cancellationToken);
        }

        return ValueTask.FromResult(result);
    }

    private static bool AdmitsCommand(DbContext? context) =>
        context?.ChangeTracker.Entries<CommandRecord>().Any(e => e.State == EntityState.Added) == true;
}
