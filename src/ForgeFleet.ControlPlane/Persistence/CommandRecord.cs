using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// The persisted AgentCommand row from SPEC §10. It stores both the instruction and the decision
/// reached for it, so a redelivery is replayed from this row alone.
/// </summary>
/// <remarks>
/// The unique index on <c>(RunId, Sequence)</c> makes the sequence a per-run stream, and the
/// unique index on <c>(RunId, IdempotencyKey)</c> makes two concurrent duplicate deliveries
/// collapse into one row rather than two. SPEC §16.4.
/// </remarks>
public sealed class CommandRecord
{
    public string CommandId { get; set; } = null!;
    public long RunId { get; set; }
    public long Sequence { get; set; }

    public string IdempotencyKey { get; set; } = null!;
    public AgentCommandType Type { get; set; }
    public string ActorId { get; set; } = null!;
    public long ExpectedRunVersion { get; set; }
    public DeliveryMode Mode { get; set; }
    public string? Message { get; set; }
    public long? GracePeriodTicks { get; set; }

    /// <summary>Stored as a JSON array: the closed enum set is stable and never queried by element.</summary>
    public List<FinalizationAction> FinalizationActions { get; set; } = [];

    /// <summary>
    /// The requested budget increase, when this is an <c>ExtendBudget</c> command. Persisted so a
    /// reused idempotency key with different limits is recognized as a different instruction rather
    /// than replayed as if it were the original (SPEC §16.4). Null for every other command type.
    /// </summary>
    public long? ExtensionInputTokenLimit { get; set; }
    public long? ExtensionOutputTokenLimit { get; set; }
    public int? ExtensionRequestLimit { get; set; }
    public int? ExtensionMaxConcurrentRequests { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Delivery state. <c>Accepted</c> proves only persistence, not execution. SPEC §12.3.</summary>
    public CommandDeliveryStatus Status { get; set; }

    /// <summary>True when the applier refused the command; <see cref="RejectionReason"/> then says why.</summary>
    public bool Rejected { get; set; }

    public CommandConflictReason? ConflictReason { get; set; }
    public CommandRejectionReason? RejectionReason { get; set; }

    /// <summary>The run state the decision produced. Null for a conflict, which changed nothing.</summary>
    public AgentRunState? ResultingState { get; set; }

    public CommandRecord WithSequence(long sequence)
    {
        Sequence = sequence;
        return this;
    }

    public static CommandRecord FromDomain(AgentCommand command, CommandApplyResult result, long sequence) => new()
    {
        CommandId = command.CommandId,
        RunId = command.RunId,
        Sequence = sequence,
        IdempotencyKey = command.IdempotencyKey,
        Type = command.Type,
        ActorId = command.ActorId,
        ExpectedRunVersion = command.ExpectedRunVersion,
        Mode = command.Mode,
        Message = command.Message,
        GracePeriodTicks = command.GracePeriod?.Ticks,
        FinalizationActions = [.. command.FinalizationActions],
        ExtensionInputTokenLimit = command.BudgetExtension?.InputTokenLimit,
        ExtensionOutputTokenLimit = command.BudgetExtension?.OutputTokenLimit,
        ExtensionRequestLimit = command.BudgetExtension?.RequestLimit,
        ExtensionMaxConcurrentRequests = command.BudgetExtension?.MaxConcurrentRequests,
        CreatedAt = command.CreatedAt,
        ExpiresAt = command.ExpiresAt,
        Status = result switch
        {
            CommandApplyResult.Rejected => CommandDeliveryStatus.Rejected,
            CommandApplyResult.Conflict => CommandDeliveryStatus.Failed,
            _ => CommandDeliveryStatus.Accepted,
        },
        Rejected = result is CommandApplyResult.Rejected,
        ConflictReason = (result as CommandApplyResult.Conflict)?.Reason,
        RejectionReason = (result as CommandApplyResult.Rejected)?.Reason,
        ResultingState = (result as CommandApplyResult.Applied)?.NewState,
    };

    public AgentCommand ToDomain() => new()
    {
        CommandId = CommandId,
        RunId = RunId,
        Sequence = Sequence,
        Type = Type,
        ActorId = ActorId,
        IdempotencyKey = IdempotencyKey,
        ExpectedRunVersion = ExpectedRunVersion,
        Mode = Mode,
        Message = Message,
        GracePeriod = GracePeriodTicks is { } ticks ? TimeSpan.FromTicks(ticks) : null,
        FinalizationActions = [.. FinalizationActions],
        // A budget extension is written as a complete tuple, so all five columns are set together or
        // none are. Matching the tuple rather than asserting each member keeps that invariant checked.
        BudgetExtension =
            ExtensionInputTokenLimit is { } input
            && ExtensionOutputTokenLimit is { } output
            && ExtensionRequestLimit is { } requests
            && ExtensionMaxConcurrentRequests is { } concurrent
                ? new BudgetExtension(input, output, requests, concurrent)
                : null,
        CreatedAt = CreatedAt,
        ExpiresAt = ExpiresAt,
    };
}
