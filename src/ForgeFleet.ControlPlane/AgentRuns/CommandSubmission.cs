using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>Whether the store found a run to apply the command to. SPEC §12.3 (404).</summary>
public enum CommandSubmissionStatus
{
    Submitted,
    RunNotFound,
    GatewayFailure,
}

public sealed record CommandSubmission(
    CommandSubmissionStatus Status,
    CommandAcceptance? Acceptance,
    string? GatewayDetail = null);

/// <summary>The applier's verdict plus the run facts the API reports back. SPEC §12.3.</summary>
public sealed record CommandAcceptance(
    string CommandId,
    string RunId,
    CommandApplyResult Result,
    long Sequence);
