namespace ForgeFleet.Contracts.Observability;

/// <summary>
/// The complete allowlist of dimensions this platform may attach to a metric label or a span
/// attribute. It is one closed set because the two surfaces must agree: a value that is worth
/// breaking a metric down by is worth correlating a trace by, and a dimension added to one without
/// the other makes the two views describe different systems. SPEC §16.11, §19.2.
/// </summary>
/// <remarks>
/// The list is deliberately small and contains no free-form text: every entry names an identity this
/// platform already mints or a value from a closed vocabulary (§10). A test enumerates it, so adding
/// an entry is a visible change rather than an incidental one.
/// </remarks>
public static class ObservabilityAttributes
{
    /// <summary>The trace's own id, emitted so a backend that indexes attributes can correlate on it.</summary>
    public static readonly ObservabilityAttribute TraceId = new("trace.id", "trace_id");

    /// <summary>The run a request or metric bucket is about. SPEC §16.11 lists it as the primary key.</summary>
    public static readonly ObservabilityAttribute RunId = new("run.id", "run_id");

    /// <summary>The attempt's external identity, which is the Gateway's grant key. SPEC §16.11, §19.2.</summary>
    public static readonly ObservabilityAttribute AttemptId = new("attempt.id", "attempt_id");

    /// <summary>The task the attempt is working on. SPEC §19.2.</summary>
    public static readonly ObservabilityAttribute TaskId = new("task.id", "task_id");

    /// <summary>The command a delivery or a lifecycle step concerns. SPEC §16.11.</summary>
    public static readonly ObservabilityAttribute CommandId = new("command.id", "command_id");

    /// <summary>The run state from <see cref="Lifecycle.AgentRunState"/>, a closed vocabulary. SPEC §11.2.</summary>
    public static readonly ObservabilityAttribute State = new("run.state", "state");

    /// <summary>The terminal outcome from <see cref="Lifecycle.AgentRunOutcome"/>. SPEC §11.2.</summary>
    public static readonly ObservabilityAttribute Outcome = new("run.outcome", "outcome");

    /// <summary>The cleanup progress from <see cref="Lifecycle.CleanupStatus"/>. SPEC §11.2, LC-13.</summary>
    public static readonly ObservabilityAttribute CleanupStatus = new("run.cleanup_status", "cleanup_status");

    /// <summary>The delivery state from <see cref="Lifecycle.CommandDeliveryStatus"/>. SPEC §12.3, §16.4.</summary>
    public static readonly ObservabilityAttribute DeliveryStatus = new("command.delivery_status", "delivery_status");

    /// <summary>Why a lease stopped being held — expired rather than released. ADR-0021.</summary>
    public static readonly ObservabilityAttribute LeaseEndReason = new("lease.end_reason", "lease_end_reason");

    /// <summary>
    /// Every dimension telemetry may carry. A test asserts this is the whole set, so a new attribute
    /// appears here and in both consumers rather than in one of them. SPEC §16.11.
    /// </summary>
    public static IReadOnlyList<ObservabilityAttribute> All { get; } =
    [
        TraceId,
        RunId,
        AttemptId,
        TaskId,
        CommandId,
        State,
        Outcome,
        CleanupStatus,
        DeliveryStatus,
        LeaseEndReason,
    ];
}
