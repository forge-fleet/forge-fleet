using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The 202 body from SPEC §12.3. <see cref="Status"/> is <c>Accepted</c>, which means only that
/// the command was recorded and will be delivered — not that the agent acted on it.
/// </summary>
public sealed record CommandAcceptedResponse(long CommandId, long RunId, string Status, long Sequence)
{
    public CommandAcceptedResponse(long commandId, long runId, long sequence)
        : this(commandId, runId, nameof(CommandDeliveryStatus.Accepted), sequence)
    {
    }
}
