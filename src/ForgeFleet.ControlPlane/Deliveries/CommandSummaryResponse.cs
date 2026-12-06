using System.Text.Json.Serialization;
using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// One command as <c>GET /v1/agent-runs/{runId}/commands</c> returns it. <see cref="DeliveryStatus"/>
/// is the command's current delivery state and <see cref="LeaseEpoch"/> the epoch that produced it,
/// omitted until a worker is first handed the command — that absence is what says the command was only
/// accepted. SPEC §12.3, ADR-0036.
/// </summary>
public sealed record CommandSummaryResponse(
    long CommandId,
    long RunId,
    long Sequence,
    AgentCommandType Type,
    DeliveryMode Mode,
    string ActorId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    CommandDeliveryStatus DeliveryStatus,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? LeaseEpoch)
{
    public static CommandSummaryResponse FromSummary(CommandSummary summary) => new(
        summary.CommandId,
        summary.RunId,
        summary.Sequence,
        summary.Type,
        summary.Mode,
        summary.ActorId,
        summary.CreatedAt,
        summary.ExpiresAt,
        summary.DeliveryStatus,
        summary.LeaseEpoch);
}
