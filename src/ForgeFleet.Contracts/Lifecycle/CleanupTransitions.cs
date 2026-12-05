using System.Collections.Frozen;

namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// The permitted moves of <see cref="CleanupStatus"/> (SPEC §11.2). Kept beside the run state
/// machine so the reconciler and any janitor decide a retry the same way instead of each
/// re-deriving "is it failed, so may it start again?".
/// </summary>
/// <remarks>
/// <c>Failed → InProgress</c> is the retry LC-13 asks for: a run keeps its outcome while cleanup is
/// attempted again. <c>InProgress → InProgress</c> is a takeover, not a repeated start: a
/// reconciliation pass that finds a run already <c>InProgress</c> executes the (idempotent) cleanup
/// itself, because there is no worker identity on the field to prove the first attempt is still alive.
/// </remarks>
public static class CleanupTransitions
{
    private static readonly FrozenDictionary<CleanupStatus, FrozenSet<CleanupStatus>> Allowed =
        new Dictionary<CleanupStatus, CleanupStatus[]>
        {
            [CleanupStatus.Pending] = [CleanupStatus.InProgress],
            [CleanupStatus.InProgress] = [CleanupStatus.InProgress, CleanupStatus.Succeeded, CleanupStatus.Failed],
            [CleanupStatus.Failed] = [CleanupStatus.InProgress],
            [CleanupStatus.Succeeded] = [],
        }.ToFrozenDictionary(kvp => kvp.Key, kvp => kvp.Value.ToFrozenSet());

    public static bool CanTransition(CleanupStatus from, CleanupStatus to) =>
        Allowed.TryGetValue(from, out var targets) && targets.Contains(to);
}
