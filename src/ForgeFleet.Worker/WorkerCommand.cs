using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Worker;

/// <summary>
/// A command the Control Plane handed to this worker, as the Worker needs it. It carries the sequence
/// so the Worker can advance its cursor, and the delivery attempt so a redelivery is recognizably the
/// same command rather than a second one. SPEC §16.4.
/// </summary>
public sealed record WorkerCommand(
    string CommandId,
    string RunId,
    long Sequence,
    AgentCommandType Type,
    int Attempt,
    string? FinalizationToken = null,
    DateTimeOffset? CredentialExpiresAt = null);
