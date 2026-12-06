namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// The single control entry point for a run. SPEC §12.3, §16.2.
/// Source and priority are assigned by the server from the authenticated identity and
/// are deliberately absent from client-supplied JSON. SPEC §9.1.
/// </summary>
public sealed class AgentCommand
{
    public required long CommandId { get; init; }
    public required long RunId { get; init; }
    public required long Sequence { get; init; }
    public required AgentCommandType Type { get; init; }
    public required string ActorId { get; init; }
    public required string IdempotencyKey { get; init; }

    /// <summary>Run version the command was written against. Mismatch is a 409 conflict. SPEC §12.3.</summary>
    public required long ExpectedRunVersion { get; init; }

    public DeliveryMode Mode { get; init; } = DeliveryMode.Enqueue;
    public string? Message { get; init; }
    public TimeSpan? GracePeriod { get; init; }
    public IReadOnlyList<FinalizationAction> FinalizationActions { get; init; } = [];
    public BudgetExtension? BudgetExtension { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }

    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;

    /// <summary>
    /// The same instruction with the sequence the Control Plane assigned when it accepted the
    /// command. A client never chooses its own position in a run's command stream, so the value
    /// supplied in a request body is replaced rather than trusted. SPEC §9.1, §12.3.
    /// </summary>
    public AgentCommand WithSequence(long sequence) => new()
    {
        CommandId = CommandId,
        RunId = RunId,
        Sequence = sequence,
        Type = Type,
        ActorId = ActorId,
        IdempotencyKey = IdempotencyKey,
        ExpectedRunVersion = ExpectedRunVersion,
        Mode = Mode,
        Message = Message,
        GracePeriod = GracePeriod,
        FinalizationActions = FinalizationActions,
        BudgetExtension = BudgetExtension,
        CreatedAt = CreatedAt,
        ExpiresAt = ExpiresAt,
    };

    /// <summary>
    /// The state a lifecycle command moves the run to, or <see langword="null"/> for a command that
    /// changes instructions without moving the run by itself. SPEC §11.2, §16.2.
    /// </summary>
    /// <remarks>
    /// <see cref="AgentCommandType.Checkpoint"/> has no target: the closed table only enters
    /// <see cref="AgentRunState.Checkpointing"/> from <see cref="AgentRunState.Terminating"/>, and that
    /// edge is the platform's forced checkpoint after writers stop (SPEC §16.6), not an operator's
    /// request to save at the next safe point. It lives here rather than in the applier because the
    /// applier and the command-permission projection must agree on it; one table, two readers.
    /// </remarks>
    public AgentRunState? TargetState => Type switch
    {
        AgentCommandType.Pause => AgentRunState.Pausing,
        AgentCommandType.Resume => AgentRunState.Running,
        AgentCommandType.Finalize or AgentCommandType.Cancel => AgentRunState.Finalizing,
        AgentCommandType.Kill => AgentRunState.Terminating,
        _ => null,
    };

    /// <summary>
    /// Whether the command may be accepted for a run in the given state. A rejected
    /// command is never silently downgraded to another mode or type. SPEC §9.1, §16.3.
    /// </summary>
    public bool IsAcceptableIn(AgentRunState state) => Type switch
    {
        // Kill and revocation outrank everything else. SPEC §9.1 precedence 1.
        AgentCommandType.Kill => !state.IsTerminal(),
        AgentCommandType.Finalize or AgentCommandType.Cancel => state is
            AgentRunState.Running or AgentRunState.Paused or AgentRunState.Pausing,
        // Ordinary steering is rejected once finalization has begun. SPEC §9.1.
        AgentCommandType.Steer or AgentCommandType.Pause or AgentCommandType.Resume
            or AgentCommandType.Checkpoint or AgentCommandType.RequestStatus => state.AcceptsOrdinarySteering(),
        // A budget change is validated against consumed budget and outstanding
        // reservations by the server, not by this predicate. SPEC §16.2, §16.5.
        AgentCommandType.ExtendBudget => state.AcceptsOrdinarySteering(),
        _ => false,
    };
}
