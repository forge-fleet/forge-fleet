namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// The seam between the leaseholder and whatever applies a command to a runtime. The Worker Controller holds the
/// lease and owns delivery bookkeeping; the dispatcher owns the hand-over to the adapter and reports whether the
/// adapter applied the instruction. It is one contract so the Worker's report is the adapter's answer rather than a
/// constant, and the Controller ↔ Supervisor transport (still open in SPEC §25) can change without touching the
/// Worker's loop. SPEC §16.4.
/// </summary>
public interface IAgentCommandDispatcher
{
    /// <summary>
    /// Hands one command to the runtime for the run the caller leases. Returns
    /// <see cref="CommandApplicationOutcome.Applied"/> only when the adapter confirmed applying the instruction, and
    /// an explicit refusal otherwise — never a silent success. SPEC §12.3, §16.3.
    /// </summary>
    Task<CommandApplication> DispatchAsync(RuntimeCommand command, CancellationToken cancellationToken);
}
