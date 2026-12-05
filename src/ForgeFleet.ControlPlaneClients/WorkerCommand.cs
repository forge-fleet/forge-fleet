using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlaneClients;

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
    DateTimeOffset? CredentialExpiresAt = null,
    DeliveryMode Mode = DeliveryMode.Enqueue,
    string? Message = null,
    TimeSpan? GracePeriod = null,
    IReadOnlyList<FinalizationAction>? Actions = null)
{
    /// <summary>
    /// The command as a runtime adapter needs it. The delivery mode travels explicitly so an adapter refuses an
    /// unsupported one instead of substituting a neighbour. SPEC §16.3.
    /// </summary>
    public ForgeFleet.Contracts.Runtime.RuntimeCommand ToRuntimeCommand() => new()
    {
        CommandId = CommandId,
        RunId = RunId,
        Type = Type,
        Mode = Mode,
        Message = Message,
        GracePeriod = GracePeriod,
        FinalizationActions = Actions ?? [],
    };
}
