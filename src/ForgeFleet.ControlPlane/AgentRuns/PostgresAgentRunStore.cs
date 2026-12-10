using ForgeFleet.Contracts.Audit;
using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;
using ForgeFleet.ControlPlane.Audit;
using ForgeFleet.ControlPlane.GitHub;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// Applies commands to runs held in PostgreSQL and creates new runs. One transaction covers the
/// run row, the command row, and the event, so neither a crash nor a concurrent duplicate
/// can leave them inconsistent. SPEC §10, §12.3, §16.4.
/// </summary>
/// <remarks>
/// Three layers guard a duplicate or a race:
/// <list type="number">
/// <item>The unique index on <c>(RunId, IdempotencyKey)</c> makes two concurrent deliveries collide in the database.</item>
/// <item><c>Version</c> is an EF concurrency token, so a stale update raises rather than overwriting.</item>
/// <item>The applier still decides legality; this class never re-derives a rule.</item>
/// </list>
/// A lost write is classified rather than surfaced: a same-key duplicate replays the winner's
/// decision, and a distinct command that lost the run's version token answers the same
/// <see cref="CommandConflictReason.VersionMismatch"/> the applier produces when it sees the stale
/// version itself. Two operators racing is an ordinary <c>409</c>, not a server fault. SPEC §12.3.
/// <para>
/// A create is guarded differently: the unique index on <c>AttemptId</c> is what makes "one run per
/// attempt" a database guarantee rather than an endpoint convention. SPEC §16.4.
/// </para>
/// </remarks>
public sealed class PostgresAgentRunStore : IAgentRunStore
{
    private sealed class SubmissionPersistenceContext
    {
        public required AgentCommand Command { get; init; }

        public required AgentRun Run { get; init; }

        public required AgentRunRecord RunRecord { get; init; }

        public required AgentCommand SequencedCommand { get; init; }

        public required CommandApplyResult Result { get; init; }

        public required long NextSequence { get; init; }

        public required CredentialRevocation Revocation { get; init; }

        public BudgetExtension? Enforced { get; init; }

        public required DateTimeOffset Now { get; init; }

        public required Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction Transaction { get; init; }

        /// <summary>The authorization verdict to commit with this mutation, when the route is gated. LC-08.</summary>
        public AuditAllowance? Allowance { get; init; }
    }

    /// <summary>
    /// The decision for one command. <paramref name="Enforced"/> is the Gateway-approved budget
    /// extension to record on the run row, so metadata holds the enforced limits, not the request.
    /// </summary>
    private sealed record CommandProcessingResult(
        CommandApplyResult? Result,
        CommandSubmission? Failure,
        BudgetExtension? Enforced = null);

    /// <summary>
    /// The credential work a command's transition did, and what the caller must still do about it.
    /// <paramref name="Scope"/> is the LLM scope a real revoke withdrew, or <see langword="null"/>. The GitHub
    /// fields describe the installation token separately: it is a different credential, and its revoke may
    /// legitimately succeed where the LLM's fails, or the other way round. ADR-0026, ADR-0039.
    /// </summary>
    private sealed record CredentialRevocation(
        bool Revoked,
        GrantScope? Scope,
        CommandSubmission? Failure,
        InstallationTokenRevocation? Installation = null);

    /// <summary>
    /// What a command must do about the run's GitHub installation token. A closed set, because the wrong default
    /// here destroys the only handle to a live credential: a column cleared without a revoke can never be revoked
    /// at all. Only <see cref="RevokeAfterCommit"/> touches the token, and it leaves the columns intact until the
    /// revoke answers. ADR-0039.
    /// </summary>
    private abstract record InstallationTokenRevocation
    {
        private InstallationTokenRevocation()
        {
        }

        /// <summary>
        /// Nothing to do: the run holds no token, or this transition does not end repository access. The sealed
        /// columns are left exactly as they are, which is the only safe answer for a state that may still use
        /// them — and for a command that was refused and changed nothing. ADR-0039.
        /// </summary>
        public sealed record Leave : InstallationTokenRevocation;

        /// <summary>
        /// The transition ends repository access, so the token is withdrawn after the command commits. The columns
        /// stay set until GitHub answers, so a failed revoke still has something for the reconciler to retry.
        /// ADR-0039.
        /// </summary>
        public sealed record RevokeAfterCommit(GitHubInstallationCredential Credential) : InstallationTokenRevocation;
    }

    private readonly ControlPlaneDbContext db;
    private readonly ILogger<PostgresAgentRunStore> logger;
    private readonly ILifecycleGatewayClient gateway;
    private readonly LifecycleOptions lifecycle;
    private readonly IGitHubCredentialClient github;

    public PostgresAgentRunStore(
        ControlPlaneDbContext db,
        ILogger<PostgresAgentRunStore> logger)
        : this(db, logger, new DisabledLifecycleGatewayClient(), new LifecycleOptions(), DisabledGitHubCredentialClient.Instance)
    {
    }

    public PostgresAgentRunStore(
        ControlPlaneDbContext db,
        ILogger<PostgresAgentRunStore> logger,
        ILifecycleGatewayClient gateway,
        LifecycleOptions lifecycle)
        : this(db, logger, gateway, lifecycle, DisabledGitHubCredentialClient.Instance)
    {
    }

    public PostgresAgentRunStore(
        ControlPlaneDbContext db,
        ILogger<PostgresAgentRunStore> logger,
        ILifecycleGatewayClient gateway,
        LifecycleOptions lifecycle,
        IGitHubCredentialClient github)
    {
        this.db = db;
        this.logger = logger;
        this.gateway = gateway;
        this.lifecycle = lifecycle;
        this.github = github;
    }
    public async Task<CommandSubmission> SubmitAsync(
        AgentCommand command,
        long projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        AuditAllowance? allowance = null)
    {
        ArgumentNullException.ThrowIfNull(command);

        try
        {
            return await SubmitOnceAsync(command, projectId, now, allowance, cancellationToken);
        }
        catch (DbUpdateException ex) when (AgentEventLog.IsSequenceCollision(ex))
        {
            // Another writer of this run took the sequence this command computed, between our read
            // and our insert. Nothing was committed, so the whole submission is retried once: the
            // retry reads the winner and either conflicts on the version or writes a fresh sequence.
            // Retrying a collision twice is a bug elsewhere, so a second collision is surfaced.
            db.ChangeTracker.Clear();

            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(ex, "Retrying a command submission for run {RunId} after an event sequence collision.", command.RunId);
            }

            return await SubmitOnceAsync(command, projectId, now, allowance, cancellationToken);
        }
    }

    private async Task<CommandSubmission> SubmitOnceAsync(
        AgentCommand command,
        long projectId,
        DateTimeOffset now,
        AuditAllowance? allowance,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Serialize every command decision on the run row. In particular, a competing command
        // must wait for an ExtendBudget Gateway mutation to commit, then validate against the new
        // version before it can perform its own external effect.
        var runRecord = await RowLocks.LockRunAsync(db, command.RunId, cancellationToken);
        if (runRecord is null || runRecord.ProjectId != projectId)
        {
            return new CommandSubmission(CommandSubmissionStatus.RunNotFound, null);
        }

        var prior = await FindPriorCommandAsync(command, cancellationToken);
        if (prior is not null)
        {
            return await ReplayCommandAsync(
                prior,
                runRecord,
                command,
                now,
                lifecycle.DefaultGracePeriod,
                transaction,
                cancellationToken);
        }

        return await SubmitNewCommandAsync(command, runRecord, now, transaction, allowance, cancellationToken);
    }

    private Task<CommandRecord?> FindPriorCommandAsync(
        AgentCommand command,
        CancellationToken cancellationToken) =>
        db.Commands.FirstOrDefaultAsync(
            c => c.RunId == command.RunId && c.IdempotencyKey == command.IdempotencyKey,
            cancellationToken);

    private static async Task<CommandSubmission> ReplayCommandAsync(
        CommandRecord prior,
        AgentRunRecord runRecord,
        AgentCommand command,
        DateTimeOffset now,
        TimeSpan defaultGracePeriod,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        CancellationToken cancellationToken)
    {
        // A replay is answered from the stored row rather than by re-deciding, so a redelivery can
        // never advance the run twice. Matched by idempotency key, which survives a client minting
        // a fresh command id on retry. SPEC §16.4.
        var replay = AgentCommandApplier.Apply(
            runRecord.ToDomain(),
            command,
            ToDecision(prior),
            now,
            defaultGracePeriod);
        await transaction.CommitAsync(cancellationToken);
        return new CommandSubmission(
            CommandSubmissionStatus.Submitted,
            new CommandAcceptance(prior.CommandId, prior.RunId, replay, prior.Sequence));
    }

    private async Task<CommandSubmission> SubmitNewCommandAsync(
        AgentCommand command,
        AgentRunRecord runRecord,
        DateTimeOffset now,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        AuditAllowance? allowance,
        CancellationToken cancellationToken)
    {
        var run = runRecord.ToDomain();
        var nextSequence = await NextSequenceAsync(command.RunId, cancellationToken);
        var sequencedCommand = command.WithSequence(nextSequence);
        var decision = await DecideCommandAsync(run, sequencedCommand, now, transaction, cancellationToken);
        if (decision.Failure is not null)
        {
            return decision.Failure;
        }

        // Failure was excluded above, so the decision carries a result. Matching it here rather than
        // asserting non-null keeps the invariant in a check the compiler can see.
        if (decision.Result is not { } result)
        {
            throw new InvalidOperationException("A decision with no failure must carry a result.");
        }
        if (result is CommandApplyResult.Conflict)
        {
            // A conflict changed nothing, so nothing is persisted — no command, no event, and no
            // sequence is consumed. The caller re-reads the run and retries. SPEC §12.3.
            await transaction.CommitAsync(cancellationToken);
            return new CommandSubmission(
                CommandSubmissionStatus.Submitted,
                new CommandAcceptance(command.CommandId, command.RunId, result, nextSequence));
        }

        var revocation = await RevokeCredentialAsync(run, result, transaction, cancellationToken);
        if (revocation.Failure is not null)
        {
            return revocation.Failure;
        }

        return await PersistSubmissionAsync(
            new SubmissionPersistenceContext
            {
                Command = command,
                Run = run,
                RunRecord = runRecord,
                SequencedCommand = sequencedCommand,
                Result = result,
                NextSequence = nextSequence,
                Revocation = revocation,
                Enforced = decision.Enforced,
                Now = now,
                Transaction = transaction,
                Allowance = allowance,
            },
            cancellationToken);
    }

    private async Task<CommandProcessingResult> DecideCommandAsync(
        AgentRun run,
        AgentCommand sequencedCommand,
        DateTimeOffset now,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (sequencedCommand.Type == AgentCommandType.ExtendBudget
            && sequencedCommand.BudgetExtension is { } extension)
        {
            var eligibility = AgentCommandApplier.ValidateBudgetExtension(run, sequencedCommand, now, extension);
            if (eligibility is not CommandApplyResult.Applied)
            {
                return new CommandProcessingResult(eligibility, null);
            }

            if (gateway is DisabledLifecycleGatewayClient)
            {
                return new CommandProcessingResult(
                    new CommandApplyResult.Rejected(CommandRejectionReason.NotImplemented),
                    null);
            }

            return await ExtendBudgetAsync(
                run,
                sequencedCommand,
                extension,
                now,
                transaction,
                cancellationToken);
        }

        return new CommandProcessingResult(
            AgentCommandApplier.Apply(run, sequencedCommand, null, now, lifecycle.DefaultGracePeriod),
            null);
    }

    private async Task<CommandProcessingResult> ExtendBudgetAsync(
        AgentRun run,
        AgentCommand sequencedCommand,
        BudgetExtension extension,
        DateTimeOffset now,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        CancellationToken cancellationToken)
    {
        GatewayBudgetExtensionOutcome gatewayOutcome;
        try
        {
            gatewayOutcome = await gateway.ExtendBudgetAsync(
                run.AttemptId,
                extension.InputTokenLimit,
                extension.OutputTokenLimit,
                extension.RequestLimit,
                extension.MaxConcurrentRequests,
                cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException
            || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            await transaction.RollbackAsync(cancellationToken);
            logger.LogWarning(ex, "Gateway unreachable while extending budget for attempt {AttemptId}.", run.AttemptId);
            return GatewayBudgetFailure();
        }

        if (gatewayOutcome == GatewayBudgetExtensionOutcome.BelowConsumedUsage)
        {
            return new CommandProcessingResult(
                new CommandApplyResult.Rejected(CommandRejectionReason.BelowConsumedUsage),
                null);
        }

        if (gatewayOutcome == GatewayBudgetExtensionOutcome.Unavailable)
        {
            await transaction.RollbackAsync(cancellationToken);
            return GatewayBudgetFailure();
        }

        return new CommandProcessingResult(
            AgentCommandApplier.ApplyValidatedBudgetExtension(
                run,
                sequencedCommand,
                null,
                now,
                extension,
                lifecycle.DefaultGracePeriod),
            null,
            gatewayOutcome.Enforced);
    }

    private static CommandProcessingResult GatewayBudgetFailure() =>
        new(
            null,
            new CommandSubmission(
                CommandSubmissionStatus.GatewayFailure,
                null,
                "The LLM Gateway was unavailable while extending the budget."));

    private async Task<CredentialRevocation> RevokeCredentialAsync(
        AgentRun run,
        CommandApplyResult result,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (result is not CommandApplyResult.Applied applied)
        {
            // A refused command changed nothing, so the credential it would have ended is still live and its seal
            // must survive. Returning null here and defaulting to "clear" downstream would destroy the only
            // handle to it. ADR-0039.
            return new CredentialRevocation(false, null, null, new InstallationTokenRevocation.Leave());
        }

        // The LLM revoke runs first because it is the one that can abort: a refused Gateway rolls the whole
        // command back, and an external effect that already happened would then contradict the restored row.
        // The GitHub revoke is not run here at all — its plaintext is handed back to the caller, which performs
        // it after this transaction commits. An irreversible call must not precede a commit that can still fail.
        // ADR-0026, ADR-0039.
        if (gateway is DisabledLifecycleGatewayClient
            || !TryGetCredentialRevocationScope(applied.NewState, out var scope))
        {
            return new CredentialRevocation(
                false,
                null,
                null,
                InstallationTokenRevocationFor(run, applied.NewState));
        }

        RevocationOutcome outcome;
        try
        {
            outcome = await gateway.RevokeAttemptAsync(run.AttemptId, scope, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or LifecycleGatewayUnavailableException)
        {
            await transaction.RollbackAsync(cancellationToken);
            LogRevocationFailure(ex, run.AttemptId, scope);
            return new CredentialRevocation(false, null, RevocationUnavailable(scope));
        }

        // An unknown attempt is a genuine fault. A known attempt with nothing live is success: a Kill
        // while Finalizing has already revoked the ordinary scope, and refusing it for having nothing
        // left to withdraw is exactly the "Kill waits on the Gateway" failure SPEC §16.2 forbids.
        if (!outcome.AttemptFound)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new CredentialRevocation(false, null, RevocationRejected(scope));
        }

        // Append CredentialRevoked only when a credential was actually withdrawn, so the event never
        // asserts a revoke that did not happen. SPEC §16.2, ADR-0026.
        return new CredentialRevocation(
            outcome.RevokedCount > 0,
            scope,
            null,
            InstallationTokenRevocationFor(run, applied.NewState));
    }

    /// <summary>
    /// What a transition must do about the run's installation token. A state that may no longer use one hands
    /// the sealed token back so the caller revokes it after the commit and clears the columns only then; every
    /// other state leaves the credential alone. <c>Finalizing</c> deliberately keeps repository access, because
    /// the agent still pushes its branch — the one place the two credentials differ. ADR-0039.
    /// </summary>
    private static InstallationTokenRevocation InstallationTokenRevocationFor(AgentRun run, AgentRunState target) =>
        RequiresGitHubRevocation(target) && run.GitHubCredential is { } credential
            ? new InstallationTokenRevocation.RevokeAfterCommit(credential)
            : new InstallationTokenRevocation.Leave();

    /// <summary>
    /// Withdraws the installation token after the command's transaction has committed, so an irreversible call
    /// to GitHub never precedes a commit that could roll back — the ordering the LLM revoke relies on. Called
    /// only with a token the committed row no longer claims.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the token is gone — GitHub accepted the revoke, rejected it as already invalid,
    /// or answered that there was nothing to withdraw — so the sealed columns may be cleared. <see langword="false"/>
    /// when the revoke failed or the host does not mint: the columns stay set, so nothing records a revoke that did
    /// not happen and the token remains revocable by a host that is enabled. ADR-0039.
    /// </returns>
    private async Task<bool> RevokeInstallationTokenAsync(GitHubInstallationCredential credential, long runId)
    {
        if (!github.Enabled)
        {
            // This host cannot revoke. Clearing here would append a CredentialRevoked for a token that is still
            // live, and the seal is the only handle an enabled host would have to withdraw it. ADR-0039.
            logger.LogWarning(
                "This host does not mint GitHub tokens, so run {RunId}'s sealed token cannot be revoked here; it lapses at its own expiry.",
                runId);
            return false;
        }

        GitHubCredentialOutcome outcome;
        try
        {
            // Not cancellable: the command has already committed, so a disconnected caller must not be the
            // reason a token stays live.
            outcome = await github.RevokeAsync(credential, CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "GitHub unreachable while revoking the installation token of run {RunId}; the reconciler retries it.", runId);
            return false;
        }

        switch (outcome)
        {
            case GitHubCredentialOutcome.Revoked:
                return true;

            case GitHubCredentialOutcome.Unrecoverable:
                // Nothing can open it, so a retry can never succeed. The token lapses at its own expiry, and
                // leaving the columns set would make every future pass retry a revoke that cannot happen.
                logger.LogWarning("The sealed installation token of run {RunId} cannot be opened; it will lapse at its own expiry.", runId);
                return true;

            default:
                // A failed revoke, and "nothing to withdraw" from a client handed a token that could not tell,
                // both keep the seal: only an answer about *this* token may clear it. ADR-0039.
                logger.LogWarning("GitHub could not revoke the installation token of run {RunId}; the reconciler retries it.", runId);
                return false;
        }
    }

    /// <summary>
    /// Clears the run's sealed installation columns in their own transaction after a revoke succeeded. Kept out
    /// of the command's transaction so the transition is never held open across a call to GitHub, and so the
    /// columns change only once GitHub has actually answered. ADR-0039.
    /// </summary>
    private async Task ClearInstallationTokenAsync(long runId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var record = await RowLocks.LockRunAsync(db, runId, cancellationToken);
        if (record is null || record.GitHubTokenCiphertext is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        record.GitHubTokenCiphertext = null;
        record.GitHubTokenExpiresAt = null;

        // The revoke really happened, so the run's history says so. Written with the clear, in the change's own
        // transaction, as ADR-0023 requires. The scope names the GitHub credential so a reader can tell it from
        // the LLM revoke the Gateway performed. ADR-0039.
        var sequence = await AgentEventLog.NextSequenceAsync(db, runId, cancellationToken);
        AgentEventLog.Append(
            db,
            runId,
            sequence,
            AgentEventNames.CredentialRevoked,
            AgentEventSource.Observed,
            now,
            new
            {
                runId,
                scope = CredentialRevocationScopes.GitHub,
            });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Whether a run in this state may no longer use a repository credential. The terminal states match the
    /// LLM revoke's all-scope set; <c>Finalizing</c> keeps repository access because the agent's finalization
    /// still pushes the branch, which is the one place the two credentials deliberately differ. ADR-0039.
    /// </summary>
    private static bool RequiresGitHubRevocation(AgentRunState state) =>
        state is AgentRunState.Terminating or AgentRunState.Checkpointing or AgentRunState.Finished;

    private static bool TryGetCredentialRevocationScope(AgentRunState state, out GrantScope? scope)
    {
        if (state == AgentRunState.Finalizing)
        {
            scope = GrantScope.Ordinary;
            return true;
        }

        scope = null;
        return state is AgentRunState.Terminating or AgentRunState.Checkpointing or AgentRunState.Finished;
    }

    private void LogRevocationFailure(Exception exception, string attemptId, GrantScope? scope)
    {
        if (scope == GrantScope.Ordinary)
        {
            logger.LogWarning(exception, "Gateway unreachable during finalization for attempt {AttemptId}.", attemptId);
        }
        else
        {
            logger.LogWarning(exception, "Gateway unreachable while revoking attempt {AttemptId}.", attemptId);
        }
    }

    private static CommandSubmission RevocationUnavailable(GrantScope? scope) =>
        new(
            CommandSubmissionStatus.GatewayFailure,
            null,
            scope == GrantScope.Ordinary
                ? "The LLM Gateway was unreachable while changing finalization access."
                : "The LLM Gateway was unreachable while revoking attempt credentials.");

    private static CommandSubmission RevocationRejected(GrantScope? scope) =>
        new(
            CommandSubmissionStatus.GatewayFailure,
            null,
            scope == GrantScope.Ordinary
                ? "The LLM Gateway could not revoke the ordinary credential before finalization."
                : "The LLM Gateway could not revoke the attempt credentials before ending access.");

    private async Task<CommandSubmission> PersistSubmissionAsync(
        SubmissionPersistenceContext context,
        CancellationToken cancellationToken)
    {
        UpdateRunRecord(context.RunRecord, context.Run, context.Result, context.Enforced);
        var record = CommandRecord.FromDomain(
            context.Command.WithSequence(context.NextSequence),
            context.Result,
            context.NextSequence);

        db.Commands.Add(record);

        // The allow is committed with the mutation it authorized, in this same transaction: a save that
        // fails rolls the audit row back with the command, so an attempted change that never landed leaves
        // no row claiming it was permitted. LC-08, ADR-0023.
        if (context.Allowance is { } allowance)
        {
            AuditLog.Stage(db, new NewAuditEvent
            {
                ProjectId = context.Run.ProjectId,
                ActorId = allowance.ActorId,
                Capability = allowance.Capability,
                Decision = AuditDecision.Allowed,
                Target = AuditTarget.ForRun(context.Run.RunId),
                Reason = AuditDecisionReason.CapabilityGranted,
                OccurredAt = context.Now,
            });
        }

        // Save the command before writing its events, so the identity column has assigned CommandId and
        // the events name the real id rather than EF's pre-insert placeholder. The transaction is still
        // open, so the command and its events remain one commit. ADR-0023.
        await db.SaveChangesAsync(cancellationToken);

        await AppendSubmissionEventsAsync(
            context.Command,
            context.Run,
            context.Result,
            record,
            context.Revocation,
            context.Now,
            cancellationToken);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await context.Transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // The run's Version token is how this write loses to a *distinct* command that moved
            // the run between our read and our write. That is the ordinary stale-version case the
            // applier reports as a conflict when it sees it, so it is a 409 here too, never a 500.
            // Placed before the DbUpdateException handler because the concurrency exception derives
            // from it. Rollback means nothing is persisted: no command row, no event row, and no
            // sequence. SPEC §12.3, §16.3, ADR-0004.
            await context.Transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            LogLostWrite(ex, context.Command);

            return await RecoverLostWriteAsync(
                context.Command,
                context.Run,
                context.NextSequence,
                context.Now,
                cancellationToken)
                ?? throw new InvalidOperationException(
                    $"Run '{context.Command.RunId}' lost its concurrency token but did not move; refusing to disguise the failure.");
        }
        catch (DbUpdateException ex) when (AgentEventLog.IsSequenceCollision(ex))
        {
            // Lost the per-run event sequence. Rolled back and left for the caller to retry once.
            await context.Transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            throw;
        }
        catch (DbUpdateException ex)
        {
            // The unique indexes lose the other races. A duplicate delivery loses
            // (RunId, IdempotencyKey) and must replay, not error. A distinct command loses
            // (RunId, Sequence) when both computed the same next number, which means another
            // command moved the run. Anything else is surfaced rather than disguised.
            await context.Transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            LogLostWrite(ex, context.Command);

            if (await RecoverLostWriteAsync(
                    context.Command,
                    context.Run,
                    context.NextSequence,
                    context.Now,
                    cancellationToken) is { } recovered)
            {
                return recovered;
            }

            throw;
        }

        // The command is committed. Only now is the installation token withdrawn: an irreversible call to
        // GitHub must never precede a commit that could still roll back, and a failed revoke leaves the sealed
        // columns set so the reconciler retries it. ADR-0039.
        if (context.Revocation.Installation is InstallationTokenRevocation.RevokeAfterCommit revoke)
        {
            await RevokeCommittedInstallationTokenAsync(
                context.Run.RunId,
                revoke.Credential,
                context.Now,
                cancellationToken);
        }

        return new CommandSubmission(
            CommandSubmissionStatus.Submitted,
            new CommandAcceptance(record.CommandId, record.RunId, context.Result, record.Sequence));
    }

    /// <summary>
    /// Withdraws a token whose transition is already committed, then clears the seal only if GitHub answered.
    /// A failure is logged and leaves the columns for the reconciler: the run is genuinely terminal either way,
    /// so the command must not be refused for it, and a token that could not be revoked lapses on its own.
    /// ADR-0039.
    /// </summary>
    private async Task RevokeCommittedInstallationTokenAsync(
        long runId,
        GitHubInstallationCredential credential,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!await RevokeInstallationTokenAsync(credential, runId))
        {
            return;
        }

        await ClearInstallationTokenAsync(runId, now, cancellationToken);
    }

    private static void UpdateRunRecord(
        AgentRunRecord runRecord,
        AgentRun run,
        CommandApplyResult result,
        BudgetExtension? enforced)
    {
        runRecord.Version = run.Version;
        runRecord.State = run.State;
        runRecord.Outcome = run.Outcome;
        runRecord.StartedAt = run.StartedAt;
        runRecord.FinishedAt = run.FinishedAt;
        runRecord.TerminationReason = run.TerminationReason;
        runRecord.GraceExpiresAt = run.GraceExpiresAt;

        // A command never clears the seal itself: only a successful revoke does, after the commit, so a token
        // whose withdrawal failed keeps the columns the reconciler selects on. This write therefore leaves the
        // installation columns untouched, and ClearInstallationTokenAsync is the one place they change.
        // ADR-0039.
        if (result is CommandApplyResult.Applied
            && enforced is { } appliedBudget)
        {
            // The Gateway clamped the request to policy; record what it enforced, not what the caller
            // asked for, so inspection never advertises a ceiling the ledger does not hold. SPEC §15.2.
            runRecord.CredentialRequestLimit = appliedBudget.RequestLimit;
            runRecord.CredentialMaxConcurrentRequests = appliedBudget.MaxConcurrentRequests;
            runRecord.CredentialInputTokenLimit = appliedBudget.InputTokenLimit;
            runRecord.CredentialOutputTokenLimit = appliedBudget.OutputTokenLimit;
        }
    }

    private async Task AppendSubmissionEventsAsync(
        AgentCommand command,
        AgentRun run,
        CommandApplyResult result,
        CommandRecord record,
        CredentialRevocation revocation,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventSequence = await AgentEventLog.NextSequenceAsync(db, command.RunId, cancellationToken);
        AgentEventLog.Append(
            db,
            command.RunId,
            eventSequence,
            result is CommandApplyResult.Rejected
                ? AgentEventNames.CommandFailed
                : AgentEventNames.CommandAccepted,
            // The platform decided and persisted this, so it is an observation rather than a claim.
            AgentEventSource.Observed,
            now,
            new
            {
                commandId = record.CommandId,
                runId = record.RunId,
                sequence = record.Sequence,
                type = record.Type.ToString(),
                status = record.Status.ToString(),
                state = run.State.ToString(),
                reason = record.ConflictReason?.ToString() ?? record.RejectionReason?.ToString(),
            });
        if (revocation.Revoked)
        {
            AgentEventLog.Append(
                db,
                command.RunId,
                eventSequence + 1,
                AgentEventNames.CredentialRevoked,
                AgentEventSource.Observed,
                now,
                new
                {
                    commandId = record.CommandId,
                    runId = record.RunId,
                    attemptId = run.AttemptId,
                    scope = revocation.Scope?.ToString(),
                });
        }
    }

    /// <summary>
    /// Turns a lost write into the answer it represents: a duplicate replay when a row already
    /// holds this idempotency key, or a version conflict when the run moved instead.
    /// </summary>
    /// <returns>
    /// The submission to report, or <see langword="null"/> when the failure is neither case and the
    /// caller must surface it.
    /// </returns>
    private async Task<CommandSubmission?> RecoverLostWriteAsync(
        AgentCommand command,
        AgentRun run,
        long lostSequence,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var winner = await db.Commands
            .AsNoTracking()
            .FirstOrDefaultAsync(
                c => c.RunId == command.RunId && c.IdempotencyKey == command.IdempotencyKey,
                cancellationToken);

        if (winner is not null)
        {
            // Same key: a duplicate delivery, answered with the winner's recorded decision. A key
            // reused for a different instruction still conflicts, which the applier decides.
            return new CommandSubmission(
                CommandSubmissionStatus.Submitted,
                new CommandAcceptance(
                    winner.CommandId,
                    winner.RunId,
                    AgentCommandApplier.Apply(
                        run,
                        command,
                        ToDecision(winner),
                        now,
                        lifecycle.DefaultGracePeriod),
                    winner.Sequence));
        }

        // No same-key winner. The decision reached no conflict, so the version this command was
        // written against matched the row we read; a row that reads differently now is the same
        // VersionMismatch the applier reports when the race is serialized instead. Checking the
        // stored version keeps an unrelated write failure from masquerading as a retryable
        // conflict. SPEC §12.3.
        var currentVersion = await db.AgentRuns
            .AsNoTracking()
            .Where(r => r.RunId == command.RunId)
            .Select(r => (long?)r.Version)
            .FirstOrDefaultAsync(cancellationToken);

        return currentVersion is { } version && version != command.ExpectedRunVersion
            ? new CommandSubmission(
                CommandSubmissionStatus.Submitted,
                new CommandAcceptance(
                    command.CommandId,
                    command.RunId,
                    new CommandApplyResult.Conflict(CommandConflictReason.VersionMismatch),
                    lostSequence))
            : null;
    }

    private void LogLostWrite(DbUpdateException ex, AgentCommand command)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(
                ex,
                "Concurrent command write for run {RunId}; classifying the loss.",
                command.RunId);
        }
    }

    public async Task<CreateRunResult> CreateAsync(
        NewAgentRun run,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);

        // A retry is answered from the stored run rather than by inserting again. Matched on the
        // attempt rather than the key: a run is one attempt's execution, so a create that arrives
        // under a fresh key is still a duplicate, not a second run. This read is only the fast path;
        // the unique index on AttemptId is what makes the rule hold against a concurrent create.
        // SPEC §10, §16.4.
        var existing = await db.AgentRuns
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.AttemptId == run.AttemptId, cancellationToken);

        if (existing is not null)
        {
            return ReplayOrConflict(existing, run, now);
        }

        // A fresh run whose deadline is already past would be born expired. Judged here rather than
        // in the endpoint so the decision sits with the store that knows no run exists yet, and so
        // the endpoint cannot reject a legitimate replay before the lookup. SPEC §3.
        if (run.Deadline <= now)
        {
            return new CreateRunResult.Rejected(CreateRunRejectionReason.DeadlineNotInFuture);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Lock the task before deciding anything: a concurrent revision append or task transition must
        // not slip between the revision check and the run insert. The lock is held until commit, so the
        // snapshot and the Proposed -> Ready move are one atomic decision. SPEC §11.1, §16.4.
        var taskRecord = await RowLocks.LockTaskAsync(db, run.TaskId, cancellationToken);
        if (taskRecord is null || taskRecord.ProjectId != run.ProjectId)
        {
            return new CreateRunResult.TaskNotFound();
        }

        // An attempt owns at most one run. Replaying the same attempt must return that run even after the
        // task has moved on, and a different key must report the attempt conflict rather than the revision
        // conflict, because the attempt is the identity the caller is retrying. SPEC §11.2, §12.3.
        var existingForAttempt = await db.AgentRuns
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.AttemptId == run.AttemptId, cancellationToken);

        if (existingForAttempt is not null)
        {
            return ReplayOrConflict(existingForAttempt, run, now);
        }

        var currentRevision = await db.TaskRevisions
            .AsNoTracking()
            .Where(r => r.TaskId == run.TaskId)
            .OrderByDescending(r => r.RequirementsRevision)
            .FirstOrDefaultAsync(cancellationToken);

        if (currentRevision is null)
        {
            throw new InvalidOperationException(
                $"Task '{run.TaskId}' has no requirements revision. SPEC §11.1.");
        }

        // The run executes the revision it named, never a silently newer one. A request for a revision the
        // task never had is not supersession — nothing exists to be superseded — so it is a 404, while a
        // revision the task has moved past is the conflict the caller resolves by naming the current one.
        // SPEC §11.1, §11.4, §12.3.
        if (run.RequirementsRevision > currentRevision.RequirementsRevision)
        {
            return new CreateRunResult.Conflicted(CreateRunConflictReason.RequirementsRevisionNotFound);
        }

        if (run.RequirementsRevision < currentRevision.RequirementsRevision)
        {
            return new CreateRunResult.Conflicted(CreateRunConflictReason.RequirementsRevisionSuperseded);
        }

        if (taskRecord.State is not (Contracts.Tasks.TaskState.Proposed or Contracts.Tasks.TaskState.Ready))
        {
            return new CreateRunResult.Conflicted(CreateRunConflictReason.TaskNotReady);
        }

        // A revision is executed at most once. The check is under the task lock; the unique index on
        // (TaskId, RequirementsRevision) is the guarantee against a race that bypasses this read.
        var revisionAlreadyHasRun = await db.AgentRuns
            .AsNoTracking()
            .AnyAsync(
                r => r.TaskId == run.TaskId && r.RequirementsRevision == run.RequirementsRevision,
                cancellationToken);

        if (revisionAlreadyHasRun)
        {
            return new CreateRunResult.Conflicted(CreateRunConflictReason.TaskRevisionAlreadyHasRun);
        }

        var taskRevision = new Contracts.Tasks.TaskRevision(
            currentRevision.TaskId,
            currentRevision.RequirementsRevision,
            currentRevision.Instruction,
            currentRevision.RepositoryUrl,
            currentRevision.Branch,
            currentRevision.CreatedAt);

        var agentRun = AgentRun.Create(
            AgentRun.UnassignedId,
            run.ProjectId,
            taskRevision,
            run.AgentId,
            run.AttemptId,
            run.Deadline,
            run.CreatedAt);

        var record = AgentRunRecord.FromDomain(agentRun, run.IdempotencyKey);

        // The id is the database's to assign. Save the run first so the identity column has filled
        // RunId, then write the started event in the same open transaction against the real id: an
        // event that referenced the pre-insert placeholder would record an id no run has. ADR-0023.
        db.AgentRuns.Add(record);

        // Binding the first run is what approves the task's requirements: it leaves Proposed for Ready in
        // the same transaction as the run, so a persisted run and a task still claiming no agent cannot
        // disagree. A task already Ready (a later revision) keeps that state. SPEC §11.1.
        if (taskRecord.State == Contracts.Tasks.TaskState.Proposed)
        {
            var task = Contracts.Tasks.Task.Restore(
                taskRecord.TaskId,
                taskRecord.ProjectId,
                taskRevision,
                taskRecord.State,
                taskRecord.CreatedAt,
                taskRecord.UpdatedAt);

            if (!task.TryTransition(Contracts.Tasks.TaskState.Ready, now))
            {
                throw new InvalidOperationException(
                    $"Task '{taskRecord.TaskId}' refused Proposed -> Ready in the run-binding transaction. SPEC §11.1.");
            }

            taskRecord.State = task.State;
            taskRecord.UpdatedAt = task.UpdatedAt;
        }

        await db.SaveChangesAsync(cancellationToken);

        // The started event is the run's first event and belongs to the same transaction as the row,
        // so a crash cannot leave a run no consumer will ever see announced. SPEC §16.4 step 1.
        AgentEventLog.Append(
            db,
            record.RunId,
            1,
            AgentEventNames.RunStarted,
            // Creation is the platform observing its own decision, not an agent's report.
            AgentEventSource.Observed,
            run.CreatedAt,
            new
            {
                runId = record.RunId,
                taskId = agentRun.TaskId,
                requirementsRevision = agentRun.RequirementsRevision,
                repositoryUrl = agentRun.RepositoryUrl,
                branch = agentRun.Branch,
                agentId = agentRun.AgentId,
                attemptId = agentRun.AttemptId,
                state = agentRun.State.ToString(),
                version = agentRun.Version,
                deadline = agentRun.Deadline,
                actorId = run.ActorId,
            });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            // The unique index on AttemptId, and the primary key, are the last line of defense when
            // two creates pass the read above. Losing that race is a duplicate, not an error.
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();

            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    ex,
                    "Concurrent create for attempt {AttemptId}; treating as a duplicate.",
                    run.AttemptId);
            }

            var winner = await db.AgentRuns
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.AttemptId == run.AttemptId, cancellationToken);

            if (winner is not null)
            {
                return ReplayOrConflict(winner, run, now);
            }

            // The insert may instead have lost the unique (TaskId, RequirementsRevision) race. That is
            // the same conflict the pre-insert read reports, not an unhandled 500. SPEC §11.1, §16.4.
            var revisionWinner = await db.AgentRuns
                .AsNoTracking()
                .AnyAsync(
                    r => r.TaskId == run.TaskId && r.RequirementsRevision == run.RequirementsRevision,
                    cancellationToken);

            if (revisionWinner)
            {
                return new CreateRunResult.Conflicted(CreateRunConflictReason.TaskRevisionAlreadyHasRun);
            }

            throw;
        }

        return new CreateRunResult.Created(record.ToDomain());
    }

    /// <summary>
    /// Scoped in SQL: the project predicate is part of the lookup, so a run owned by another project
    /// is indistinguishable from one that does not exist. SPEC §12.3, ADR-0030.
    /// </summary>
    public async Task<AgentRun?> FindAsync(
        long runId,
        long projectId,
        CancellationToken cancellationToken)
    {
        var record = await db.AgentRuns
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.RunId == runId && r.ProjectId == projectId, cancellationToken);

        // The store returns the domain run, never the row: a persistence class must not escape the
        // persistence boundary, because a caller would then depend on the schema. ADR-0030.
        return record?.ToDomain();
    }

    /// <summary>
    /// Keyset-paged, project-scoped list of runs, newest first. The predicate and the ordering are the
    /// composite <c>(ProjectId, RunId)</c> index, so a page is a range scan with no in-memory sort.
    /// SPEC §12.3, ADR-0032.
    /// </summary>
    public async Task<AgentRunPage> ListAsync(
        AgentRunListQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Max, 1);

        var runs = db.AgentRuns.AsNoTracking().Where(r => r.ProjectId == query.ProjectId);

        // Each filter is a caller-supplied restriction on the project's own runs, so it narrows the set
        // rather than widening it. A null filter is "no restriction", not "match a null column".
        if (query.State is { } state)
        {
            runs = runs.Where(r => r.State == state);
        }

        if (query.TaskId is { } taskId)
        {
            runs = runs.Where(r => r.TaskId == taskId);
        }

        if (query.AttemptId is { } attemptId)
        {
            runs = runs.Where(r => r.AttemptId == attemptId);
        }

        if (query.AgentId is { } agentId)
        {
            runs = runs.Where(r => r.AgentId == agentId);
        }

        if (query.CreatedAfter is { } createdAfter)
        {
            runs = runs.Where(r => r.CreatedAt > createdAfter);
        }

        // The cursor is exclusive on run id: a page resumes strictly older than the last row handed
        // back, so a concurrently created run — which is always newer — cannot shift or repeat a row.
        if (query.AfterRunId is { } afterRunId)
        {
            runs = runs.Where(r => r.RunId < afterRunId);
        }

        // One extra row distinguishes "the page was full" from "that was everything". The live lease
        // is projected with the row so an offline run is a fact the read carries, not one a surface has
        // to invent from a missing heartbeat it never received. SPEC §11.3, §16.10.
        var rows = await runs
            .OrderByDescending(r => r.RunId)
            .Take(query.Max + 1)
            .Select(r => new
            {
                Run = r,
                Lease = db.Leases
                    .Where(l => l.RunId == r.RunId && l.EndedAt == null)
                    .OrderByDescending(l => l.LeaseEpoch)
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > query.Max;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var summaries = rows.ConvertAll(row => ToSummary(row.Run, row.Lease));

        // The cursor is the last run id handed back, so a resumed read neither repeats nor skips the
        // boundary. An empty page leaves the caller's cursor where it was.
        var nextRunId = summaries.Count > 0 ? summaries[^1].RunId : query.AfterRunId;

        return new AgentRunPage(summaries, nextRunId, hasMore);
    }

    /// <summary>
    /// Projects a row onto the list summary. A list carries what an operator scans — identity, state,
    /// timing, fence, and whether the live lease still has a heartbeat — and never the credential or
    /// workspace detail an inspection adds, so the projection is explicit rather than a whole-row
    /// pass-through. SPEC §12.3, §16.10, ADR-0032.
    /// </summary>
    private static AgentRunSummary ToSummary(AgentRunRecord row, LeaseRecord? lease) => new(
        row.RunId,
        row.TaskId,
        row.RequirementsRevision,
        row.AgentId,
        row.AttemptId,
        row.State,
        row.Outcome,
        row.CleanupStatus,
        row.Version,
        row.LeaseEpoch,
        lease?.HeartbeatAt,
        lease?.ExpiresAt,
        row.CreatedAt,
        row.Deadline,
        row.StartedAt,
        row.FinishedAt);

    /// <summary>
    /// Answers a create that found an existing run for the attempt. Only the create that made the
    /// run is a replay; a different key asking for different work is a conflict, because returning
    /// the stored run would report success for a create that never happened. A replay of a run that
    /// has already reached its deadline is refused rather than replayed, so a late retry cannot
    /// revive an expired attempt. SPEC §3, §16.3, §16.4.
    /// </summary>
    /// <remarks>
    /// The attempt lookup is global because the unique index is, but a run is only replayed to the
    /// project that owns it. A caller in project B naming project A's attempt id and key gets the same
    /// <c>409</c> any other duplicate gets, never A's run body — the attempt id and key are
    /// caller-supplied, so neither can be the tenancy boundary (ADR-0030).
    /// </remarks>
    private static CreateRunResult ReplayOrConflict(
        AgentRunRecord existing,
        NewAgentRun requested,
        DateTimeOffset now)
    {
        var isSameCreate = existing.ProjectId == requested.ProjectId
            && string.Equals(
                existing.CreateIdempotencyKey,
                requested.IdempotencyKey,
                StringComparison.Ordinal)
            && existing.TaskId == requested.TaskId
            && existing.RequirementsRevision == requested.RequirementsRevision
            && existing.AgentId == requested.AgentId;

        if (!isSameCreate)
        {
            return new CreateRunResult.Conflicted(CreateRunConflictReason.AttemptAlreadyHasRun);
        }

        return existing.Deadline <= now
            ? new CreateRunResult.Conflicted(CreateRunConflictReason.ReplayOfExpiredRun)
            : new CreateRunResult.Replayed(existing.ToDomain());
    }

    /// <summary>
    /// The next sequence for this run: one past the highest command already written. Reading the
    /// maximum rather than counting rows keeps the number stable if a row is ever soft-deleted, and the
    /// unique index catches two transactions that compute the same value.
    /// </summary>
    private async Task<long> NextSequenceAsync(long runId, CancellationToken cancellationToken)
    {
        var highest = await db.Commands
            .Where(c => c.RunId == runId)
            .Select(c => (long?)c.Sequence)
            .MaxAsync(cancellationToken);

        return (highest ?? 0) + 1;
    }

    /// <summary>
    /// The decision stored alongside the command. A <c>Rejected</c> record always carries its
    /// reason, so the throw is a corrupt-row guard rather than a reachable branch.
    /// </summary>
    private static CommandDecision ToDecision(CommandRecord record) => record.Rejected switch
    {
        true when record.RejectionReason is { } reason =>
            new CommandDecision(record.ToDomain(), new CommandApplyResult.Rejected(reason)),
        true => throw new InvalidOperationException(
            $"Command '{record.CommandId}' is marked rejected without a reason."),
        false => new CommandDecision(
            record.ToDomain(),
            record.ConflictReason is { } conflict
                ? new CommandApplyResult.Conflict(conflict)
                : new CommandApplyResult.Applied(
                    record.ResultingState
                    ?? throw new InvalidOperationException(
                        $"Command '{record.CommandId}' has no resulting state."))),
    };
}
