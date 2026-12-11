using System.Collections.Frozen;

namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// The permitted edges of the AgentRun state machine (SPEC §11.2) and the state
/// predicates the rest of the platform depends on. Kept in Contracts so the
/// Control Plane and the Worker cannot disagree about what is legal.
/// </summary>
public static class AgentRunTransitions
{
    private static readonly FrozenDictionary<AgentRunState, FrozenSet<AgentRunState>> Allowed =
        new Dictionary<AgentRunState, AgentRunState[]>
        {
            [AgentRunState.Pending] = [AgentRunState.Starting],
            // Starting -> Pending is the lease-expiry requeue: a run whose holder vanished before any
            // work began returns to the queue so the next claim reuses it at a higher epoch. SPEC §11.2,
            // §11.3, ADR-0021.
            [AgentRunState.Starting] = [AgentRunState.Running, AgentRunState.Terminating, AgentRunState.Pending],
            [AgentRunState.Running] =
            [
                AgentRunState.Pausing,
                AgentRunState.Finalizing,
                AgentRunState.Terminating,
            ],
            [AgentRunState.Pausing] = [AgentRunState.Paused, AgentRunState.Terminating],
            [AgentRunState.Paused] =
            [
                AgentRunState.Running,
                AgentRunState.Finalizing,
                AgentRunState.Terminating,
            ],
            // A Finalizing run whose adapter reports its result may finish directly (issue #86). A run that
            // exhausts its grace instead takes Finalizing -> Terminating (SPEC §11.2).
            [AgentRunState.Finalizing] = [AgentRunState.Terminating, AgentRunState.Finished],
            [AgentRunState.Terminating] =
            [
                AgentRunState.Checkpointing,
                AgentRunState.Finished,
            ],
            [AgentRunState.Checkpointing] = [AgentRunState.Finished],
            [AgentRunState.Finished] = [],
        }.ToFrozenDictionary(kvp => kvp.Key, kvp => kvp.Value.ToFrozenSet());

    public static bool CanTransition(AgentRunState from, AgentRunState to) =>
        Allowed.TryGetValue(from, out var targets) && targets.Contains(to);

    public static IReadOnlySet<AgentRunState> AllowedFrom(AgentRunState from) =>
        Allowed.TryGetValue(from, out var targets) ? targets : FrozenSet<AgentRunState>.Empty;

    public static bool IsTerminal(this AgentRunState state) => state is AgentRunState.Finished;

    /// <summary>
    /// States in which ordinary work may still happen, so the Gateway must keep
    /// enforcing the ordinary budget rather than the finalization reserve. SPEC §16.5.
    /// A paused run has confirmed cessation of new LLM turns, so it is not included.
    /// </summary>
    public static bool AcceptsOrdinaryLlmWork(this AgentRunState state) =>
        state is AgentRunState.Starting or AgentRunState.Running;

    /// <summary>
    /// States in which the hard limit, revocation, and forced termination take effect
    /// without waiting for graceful finalization. SPEC §16.5, §9.1.
    /// </summary>
    public static bool RequiresImmediateAccessRevocation(this AgentRunState state) =>
        state is AgentRunState.Terminating
            or AgentRunState.Checkpointing
            or AgentRunState.Finished;

    /// <summary>
    /// Once a run enters Finalizing, ordinary steering is rejected. SPEC §9.1.
    /// </summary>
    public static bool AcceptsOrdinarySteering(this AgentRunState state) =>
        state is AgentRunState.Running or AgentRunState.Paused;
}
