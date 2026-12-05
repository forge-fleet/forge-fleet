namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Decides what a control command does to a run. This is the application layer of the "single
/// control entry point" in SPEC §12.3: the run API, the scheduler, and any reconciliation job
/// reach a decision through this one function so they cannot disagree about legality.
/// </summary>
/// <remarks>
/// The function is pure: it reads the run and the caller-supplied prior decision and mutates only
/// <paramref name="run"/>. Persistence is the caller's job, which keeps this assembly free of I/O
/// (ADR-0001) and makes the rules testable without a database.
/// <para>
/// Checks run in a fixed order and each is a full stop, so a command that fails an earlier check
/// is never judged by a later one:
/// </para>
/// <list type="number">
/// <item>Idempotency: an equivalent prior delivery replays its recorded decision. SPEC §16.4.</item>
/// <item>Optimistic concurrency: a stale <see cref="AgentCommand.ExpectedRunVersion"/> conflicts before any change. SPEC §12.3.</item>
/// <item>Expiry: a command past its deadline is rejected, never applied. SPEC §16.4.</item>
/// <item>Budget extension: its pure eligibility decision is made before the Gateway is called. SPEC §16.2.</item>
/// <item>Acceptance: delegated to <see cref="AgentCommand.IsAcceptableIn"/>. SPEC §9.1.</item>
/// <item>Transition: delegated to <see cref="AgentRun.TryTransition"/>. SPEC §11.2.</item>
/// </list>
/// </remarks>
/// <param name="run">The run to change. Untouched unless the result is <see cref="CommandApplyResult.Applied"/>.</param>
/// <param name="command">The command to decide.</param>
/// <param name="prior">
/// The decision already recorded for this command id or idempotency key, or <see langword="null"/>
/// when the command is new. The caller loads it from whatever store owns command history.
/// </param>
/// <param name="now">Server-assigned time used for expiry and for transition timestamps.</param>
/// <param name="defaultGracePeriod">
/// The graceful window applied to a <c>Finalize</c> or <c>Cancel</c> whose command carries no
/// <c>GracePeriod</c>. It is a value the caller owns because policy owns it, and passing it keeps this
/// function pure while still bounding every finalization (SPEC §11.2, §16.5).
/// </param>
/// <returns>
/// <see cref="CommandApplyResult.Applied"/> when the run changed,
/// <see cref="CommandApplyResult.Rejected"/> when the command itself may not be applied, or
/// <see cref="CommandApplyResult.Conflict"/> when the run moved underneath the command.
/// </returns>
/// <exception cref="ArgumentException">
/// The command names a different run than <paramref name="run"/>. That is a caller bug, not a
/// decision about the command.
/// </exception>
public static class AgentCommandApplier
{
    public static CommandApplyResult Apply(
        AgentRun run,
        AgentCommand command,
        CommandDecision? prior,
        DateTimeOffset now,
        TimeSpan defaultGracePeriod)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(command);

        if (!string.Equals(run.RunId, command.RunId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Command '{command.CommandId}' targets run '{command.RunId}', not '{run.RunId}'.",
                nameof(command));
        }

        if (prior is not null)
        {
            return Replay(prior, command);
        }

        return Decide(run, command, now, defaultGracePeriod);
    }

    public static CommandApplyResult ApplyValidatedBudgetExtension(
        AgentRun run,
        AgentCommand command,
        CommandDecision? prior,
        DateTimeOffset now,
        BudgetExtension extension,
        TimeSpan defaultGracePeriod)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(extension);

        if (!string.Equals(run.RunId, command.RunId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Command '{command.CommandId}' targets run '{command.RunId}', not '{run.RunId}'.",
                nameof(command));
        }

        if (prior is not null)
        {
            return Replay(prior, command);
        }

        if (command.Type != AgentCommandType.ExtendBudget)
        {
            return Decide(run, command, now, defaultGracePeriod);
        }

        var eligibility = ValidateBudgetExtension(run, command, now, extension);
        if (eligibility is not CommandApplyResult.Applied)
        {
            return eligibility;
        }

        run.AdvanceVersion();
        return new CommandApplyResult.Applied(run.State);
    }

    /// <summary>
    /// Makes the pure Control Plane decision for a budget extension before any Gateway side effect.
    /// Does not mutate <paramref name="run"/>. SPEC §12.3, §16.2.
    /// </summary>
    public static CommandApplyResult ValidateBudgetExtension(
        AgentRun run,
        AgentCommand command,
        DateTimeOffset now,
        BudgetExtension extension)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(extension);

        if (!string.Equals(run.RunId, command.RunId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Command '{command.CommandId}' targets run '{command.RunId}', not '{run.RunId}'.",
                nameof(command));
        }

        if (command.Type != AgentCommandType.ExtendBudget)
        {
            throw new ArgumentException("Only ExtendBudget commands can be validated here.", nameof(command));
        }

        // Check the optimistic token before expiry or budget shape, just as the ordinary command
        // decision does, so a stale client always gets the same conflict.
        if (command.ExpectedRunVersion != run.Version)
        {
            return new CommandApplyResult.Conflict(CommandConflictReason.VersionMismatch);
        }

        if (command.IsExpired(now))
        {
            return new CommandApplyResult.Rejected(CommandRejectionReason.Expired);
        }

        if (!command.IsAcceptableIn(run.State))
        {
            return new CommandApplyResult.Rejected(CommandRejectionReason.NotAcceptableInCurrentState);
        }

        if (extension.InputTokenLimit < 1
            || extension.OutputTokenLimit < 1
            || extension.RequestLimit < 1
            || extension.MaxConcurrentRequests < 1)
        {
            return new CommandApplyResult.Rejected(CommandRejectionReason.InvalidBudgetExtension);
        }

        return new CommandApplyResult.Applied(run.State);
    }

    /// <summary>
    /// The stored answer for a command we have already seen. Only an equivalent delivery may read
    /// it: reusing a command id or idempotency key for a different instruction would report an
    /// outcome for work that never happened, so that is a conflict rather than a replay.
    /// SPEC §16.4.
    /// </summary>
    private static CommandApplyResult Replay(CommandDecision prior, AgentCommand command) =>
        IsSameIntent(prior.Command, command)
            ? prior.Result
            : new CommandApplyResult.Conflict(CommandConflictReason.IdempotencyKeyReuse);

    /// <summary>
    /// Two deliveries carry the same intent when the caller-supplied instruction matches.
    /// Server-assigned fields — <see cref="AgentCommand.CommandId"/>,
    /// <see cref="AgentCommand.Sequence"/>, <see cref="AgentCommand.CreatedAt"/>, and
    /// <see cref="AgentCommand.ExpiresAt"/> — are excluded on purpose: a client that retries one
    /// HTTP request has them minted again, and that must still be recognized as a duplicate.
    /// SPEC §16.4.
    /// </summary>
    public static bool IsSameIntent(AgentCommand recorded, AgentCommand candidate) =>
        ReferenceEquals(recorded, candidate)
        || (string.Equals(recorded.RunId, candidate.RunId, StringComparison.Ordinal)
            && string.Equals(recorded.IdempotencyKey, candidate.IdempotencyKey, StringComparison.Ordinal)
            && string.Equals(recorded.ActorId, candidate.ActorId, StringComparison.Ordinal)
            && recorded.Type == candidate.Type
            && recorded.ExpectedRunVersion == candidate.ExpectedRunVersion
            && recorded.Mode == candidate.Mode
            && string.Equals(recorded.Message, candidate.Message, StringComparison.Ordinal)
            && recorded.GracePeriod == candidate.GracePeriod
            && Equals(recorded.BudgetExtension, candidate.BudgetExtension)
            && recorded.FinalizationActions.SequenceEqual(candidate.FinalizationActions));

    private static CommandApplyResult Decide(
        AgentRun run,
        AgentCommand command,
        DateTimeOffset now,
        TimeSpan defaultGracePeriod)
    {
        // A stale expected version means the caller decided against a run that has since moved.
        // Checking it first keeps every later answer about the run's real state.
        if (command.ExpectedRunVersion != run.Version)
        {
            return new CommandApplyResult.Conflict(CommandConflictReason.VersionMismatch);
        }

        if (command.IsExpired(now))
        {
            return new CommandApplyResult.Rejected(CommandRejectionReason.Expired);
        }

        // The store must call ValidateBudgetExtension before asking the Gateway to update its
        // ledger. This plain applier has no Gateway and therefore refuses to guess. SPEC §16.2, §9.1.
        if (command.Type == AgentCommandType.ExtendBudget)
        {
            return new CommandApplyResult.Rejected(CommandRejectionReason.NotImplemented);
        }

        if (!command.IsAcceptableIn(run.State))
        {
            return new CommandApplyResult.Rejected(CommandRejectionReason.NotAcceptableInCurrentState);
        }

        if (TargetState(command.Type) is not { } target)
        {
            // Instruction-only command: recorded against the run but with no lifecycle edge.
            // Advancing the version makes a command written against the pre-acceptance view
            // conflict instead of being applied on a stale one. SPEC §12.3.
            run.AdvanceVersion();
            return new CommandApplyResult.Applied(run.State);
        }

        if (!run.TryTransition(target, now))
        {
            return new CommandApplyResult.Conflict(CommandConflictReason.IllegalTransition);
        }

        if (OutcomeFor(command.Type) is { } outcome)
        {
            run.SetOutcome(outcome);
        }

        if (run.State is AgentRunState.Finalizing)
        {
            run.BoundFinalizationGrace(now, command.GracePeriod ?? defaultGracePeriod);
        }

        return new CommandApplyResult.Applied(run.State);
    }

    /// <summary>
    /// The state a lifecycle command moves the run to, or <see langword="null"/> for commands
    /// that change instructions without moving the run by themselves. SPEC §11.2, §16.2.
    /// </summary>
    /// <remarks>
    /// <see cref="AgentCommandType.Checkpoint"/> has no target here: the closed table only enters
    /// <see cref="AgentRunState.Checkpointing"/> from <see cref="AgentRunState.Terminating"/>, and
    /// that edge is the platform's forced checkpoint after writers stop (SPEC §16.6), not an
    /// operator's request to save at the next safe point.
    /// </remarks>
    private static AgentRunState? TargetState(AgentCommandType type) => type switch
    {
        AgentCommandType.Pause => AgentRunState.Pausing,
        AgentCommandType.Resume => AgentRunState.Running,
        AgentCommandType.Finalize or AgentCommandType.Cancel => AgentRunState.Finalizing,
        AgentCommandType.Kill => AgentRunState.Terminating,
        _ => null,
    };

    /// <summary>
    /// The outcome a command implies. Only a command that ends the run outright has one — <c>Kill</c> and
    /// <c>Cancel</c> stop it here, so their outcome is final. <c>Finalize</c> does not: it asks the agent to
    /// finish, and only the platform knows whether it did, so the terminal step stamps
    /// <c>Completed</c>/<c>Failed</c>/<c>Lost</c> from what actually happened. Stamping <c>Completed</c>
    /// here would make a finalization whose grace expired read as a success. SPEC §11.2, §16.5.
    /// </summary>
    private static AgentRunOutcome? OutcomeFor(AgentCommandType type) => type switch
    {
        AgentCommandType.Kill => AgentRunOutcome.Killed,
        AgentCommandType.Cancel => AgentRunOutcome.Cancelled,
        _ => null,
    };
}
