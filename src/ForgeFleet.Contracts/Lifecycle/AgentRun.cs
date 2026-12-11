using ForgeFleet.Contracts.Tasks;

namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Execution state of one attempt. SPEC §10, §11.2.
/// </summary>
public sealed class AgentRun
{
    /// <summary>The value a run carries before the database assigns its identity.</summary>
    public const long UnassignedId = 0;

    public required long RunId { get; init; }

    /// <summary>
    /// The project this run belongs to. Every resource in SPEC §10 is bound to a project, and the
    /// Control Plane derives this from the authenticated identity rather than the request body.
    /// </summary>
    public required long ProjectId { get; init; }

    /// <summary>The minted task key this run executes. SPEC §10.</summary>
    public required long TaskId { get; init; }

    /// <summary>
    /// The requirements revision this run was created from. Fixed at create time, so a later revision of
    /// the same task never changes what this run was asked to do. SPEC §11.1, §11.4.
    /// </summary>
    public required long RequirementsRevision { get; init; }

    /// <summary>The repository URL snapshot this run was created from. SPEC §10, §11.1.</summary>
    public required string RepositoryUrl { get; init; }

    /// <summary>The branch snapshot this run was created from. SPEC §10, §11.1.</summary>
    public required string Branch { get; init; }

    /// <summary>The instruction snapshot this run was created from, stored verbatim. SPEC §11.4.</summary>
    public required string Instruction { get; init; }

    public required string AgentId { get; init; }
    public required string AttemptId { get; init; }
    public string? WorkspaceId { get; init; }

    /// <summary>Runtime session handle, when the runtime can supply one. Never trusted as authority.</summary>
    public string? RuntimeSessionId { get; set; }

    public AgentRunState State { get; private set; } = AgentRunState.Pending;
    public AgentRunOutcome? Outcome { get; private set; }

    /// <summary>
    /// Progress of resource reclamation, moved only through <see cref="TryAdvanceCleanup"/> so the
    /// permitted moves live in <see cref="CleanupTransitions"/> rather than in whichever writer
    /// happens to update the row. SPEC §11.2, LC-13.
    /// </summary>
    public CleanupStatus CleanupStatus { get; private set; } = CleanupStatus.Pending;

    /// <summary>
    /// The instant cleanup reached <see cref="CleanupStatus.Succeeded"/>, or <see langword="null"/> while it
    /// has not. Recorded so cleanup duration is a measurement rather than an inference: without it a
    /// status view can only say that cleanup happened, not how long it took. SPEC §16.11, §19.2, LC-13.
    /// </summary>
    public DateTimeOffset? CleanupCompletedAt { get; private set; }

    /// <summary>Optimistic concurrency token. Commands carry the version they were written against. SPEC §12.3.</summary>
    public long Version { get; private set; }

    /// <summary>Fencing epoch. Results from a lower epoch are rejected. SPEC §11.3.</summary>
    public long LeaseEpoch { get; private set; }

    public DateTimeOffset Deadline { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }

    /// <summary>
    /// Why the platform ordered termination, or <see langword="null"/> when it is ending for another
    /// reason (an operator's <c>Kill</c> or <c>Cancel</c>, or a startup failure, each of which already
    /// stamped its own outcome). The reconciler needs it on the row so a later pass — possibly in
    /// another instance — knows which outcome to give the run when it reaches <c>Finished</c>.
    /// SPEC §11.2, §16.5.
    /// </summary>
    public RunTerminationReason? TerminationReason { get; private set; }

    /// <summary>
    /// The instant a graceful shutdown must be complete. Set when the run enters <c>Finalizing</c> or
    /// <c>Terminating</c>, from the command's <c>GracePeriod</c> when it supplied one and the configured
    /// default otherwise, so no shutdown waits forever on an agent that may never report back. While
    /// <c>Finalizing</c> a passed bound forces <c>Terminating</c>; while <c>Terminating</c> it forces
    /// <c>Finished</c> (SPEC §11.2).
    /// </summary>
    public DateTimeOffset? GraceExpiresAt { get; private set; }

    /// <summary>
    /// What the Control Plane records about this attempt's credential, or <see langword="null"/> when no
    /// credential has been minted. It is metadata only; the raw token is never persisted (ADR-0026).
    /// </summary>
    public AttemptCredentialMetadata? Credential { get; init; }

    /// <summary>
    /// The run's GitHub App installation token, sealed, and its expiry; <see langword="null"/> when no token
    /// was minted. The raw token never lives here — only what survives a restart so any instance can revoke
    /// it. ADR-0039.
    /// </summary>
    public GitHubInstallationCredential? GitHubCredential { get; private set; }

    /// <summary>
    /// Drops the sealed installation token after the access it authorized has ended. Only a transition that
    /// withdraws the token calls this, so a run cannot report holding a credential the platform already
    /// revoked — or failed to revoke and left to lapse. ADR-0039.
    /// </summary>
    public void ClearGitHubCredential() => GitHubCredential = null;

    public RunBudget Budget { get; init; } = RunBudget.Unlimited;

    /// <summary>
    /// A run that has just been accepted and not yet assigned: <see cref="AgentRunState.Pending"/>,
    /// version 0, and no lease. The server picks every field the client must not choose, so the
    /// create endpoint has no way to persist a caller-supplied state, version, or fencing epoch.
    /// SPEC §9.1, §11.2, §12.3.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="deadline"/> is not after <paramref name="createdAt"/>. Every attempt has a
    /// bounded lifetime, so a run that is born expired is a caller bug rather than a state.
    /// SPEC §3.
    /// </exception>
    /// <param name="runId">
    /// The run id, or <c>0</c> for a run the database will number on insert. A non-zero id is a caller
    /// that already knows it; zero is the one permitted "not yet assigned" value, named by
    /// <see cref="UnassignedId"/> so it is not a bare magic number at the call site.
    /// </param>
    /// <param name="taskRevision">
    /// The immutable task revision this run executes. Its instruction, repository URL, branch, task id,
    /// and revision number are copied into the run so a later revision cannot change what it was asked
    /// to do. SPEC §10, §11.1, §11.4.
    /// </param>
    public static AgentRun Create(
        long runId,
        long projectId,
        TaskRevision taskRevision,
        string agentId,
        string attemptId,
        DateTimeOffset deadline,
        DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(taskRevision);
        ArgumentOutOfRangeException.ThrowIfNegative(runId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(projectId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(taskRevision.TaskId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(taskRevision.RequirementsRevision);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRevision.RepositoryUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRevision.Branch);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRevision.Instruction);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);

        if (deadline <= createdAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(deadline),
                deadline,
                "A run's deadline must be after its creation time; every attempt has a bounded lifetime. SPEC §3.");
        }

        return new AgentRun
        {
            RunId = runId,
            ProjectId = projectId,
            TaskId = taskRevision.TaskId,
            RequirementsRevision = taskRevision.RequirementsRevision,
            RepositoryUrl = taskRevision.RepositoryUrl,
            Branch = taskRevision.Branch,
            Instruction = taskRevision.Instruction,
            AgentId = agentId,
            AttemptId = attemptId,
            Deadline = deadline,
            CreatedAt = createdAt,
        };
    }

    /// <summary>
    /// Rebuilds a run from persisted state. Used by a store when loading a row; every other
    /// caller should let <see cref="TryTransition"/> move the run, so the fields with private
    /// setters stay writable only through the state machine.
    /// </summary>
    public static AgentRun Restore(AgentRunSnapshot snapshot, RunBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        return new AgentRun
        {
            RunId = snapshot.RunId,
            ProjectId = snapshot.ProjectId,
            TaskId = snapshot.TaskId,
            RequirementsRevision = snapshot.RequirementsRevision,
            RepositoryUrl = snapshot.RepositoryUrl,
            Branch = snapshot.Branch,
            Instruction = snapshot.Instruction,
            AgentId = snapshot.AgentId,
            AttemptId = snapshot.AttemptId,
            WorkspaceId = snapshot.WorkspaceId,
            RuntimeSessionId = snapshot.RuntimeSessionId,
            State = snapshot.State,
            Outcome = snapshot.Outcome,
            CleanupStatus = snapshot.CleanupStatus,
            CleanupCompletedAt = snapshot.CleanupCompletedAt,
            Version = snapshot.Version,
            LeaseEpoch = snapshot.LeaseEpoch,
            Deadline = snapshot.Deadline,
            CreatedAt = snapshot.CreatedAt,
            StartedAt = snapshot.StartedAt,
            FinishedAt = snapshot.FinishedAt,
            TerminationReason = snapshot.TerminationReason,
            GraceExpiresAt = snapshot.GraceExpiresAt,
            Credential = snapshot.Credential,
            GitHubCredential = snapshot.GitHubCredential,
            Budget = budget ?? RunBudget.Unlimited,
        };
    }

    /// <summary>
    /// Applies a transition, rejecting edges that the state machine does not permit.
    /// Returns false instead of throwing so callers running under at-least-once delivery can
    /// treat a duplicate as a no-op. SPEC §11.2, §16.4.
    /// </summary>
    public bool TryTransition(AgentRunState to, DateTimeOffset now)
    {
        if (!AgentRunTransitions.CanTransition(State, to))
        {
            return false;
        }

        if (to == AgentRunState.Running && StartedAt is null)
        {
            StartedAt = now;
        }

        if (to == AgentRunState.Finished)
        {
            FinishedAt = now;
        }

        State = to;
        Version++;
        return true;
    }

    /// <summary>
    /// Advances the concurrency token for an accepted command that records an instruction
    /// without moving the run to another state, such as a steer. A command written against the
    /// pre-acceptance view then conflicts instead of being applied on a stale one.
    /// SPEC §12.3, §16.4.
    /// </summary>
    internal void AdvanceVersion() => Version++;

    /// <summary>
    /// Advances the fencing epoch and returns it, which is what a granted lease carries. Only the
    /// lease grant path calls this, in the same transaction that inserts the lease and moves
    /// <c>Pending → Starting</c>, so a holder's epoch is never handed out twice. A write presented
    /// under any other epoch is refused. SPEC §11.3, ADR-0021.
    /// </summary>
    /// <remarks>
    /// The epoch lives on the run rather than on a counter table because it is the run's own fence:
    /// the current holder is whoever presents the run's epoch with a live lease. Advancing it is
    /// therefore a run mutation and belongs here, next to the transition table, instead of being a
    /// number the store increments on a row it happens to hold.
    /// </remarks>
    public long AdvanceLeaseEpoch() => ++LeaseEpoch;

    /// <summary>
    /// Records why the run will end. It does not stamp <see cref="FinishedAt"/>: a command that moves the
    /// run to <c>Finalizing</c> or <c>Terminating</c> sets the intended outcome before the run has actually
    /// finished, and only the move to <see cref="AgentRunState.Finished"/> may record when it did.
    /// SPEC §11.2.
    /// </summary>
    public void SetOutcome(AgentRunOutcome outcome) => Outcome = outcome;

    /// <summary>
    /// Records why the platform is forcing this run to stop and moves it to
    /// <see cref="AgentRunState.Terminating"/>. The outcome is stamped later, when the run reaches
    /// <see cref="AgentRunState.Finished"/>, so a crash between the two still leaves the reason on the
    /// row for the next pass. SPEC §11.2, §16.5.
    /// </summary>
    /// <remarks>
    /// A run that never started — still <c>Pending</c> — takes the state machine's documented
    /// "startup failure" path of <c>Pending → Starting → Terminating</c>, because the closed table in
    /// SPEC §11.2 has no direct <c>Pending → Terminating</c> edge. The start is bookkeeping inside this
    /// one call, not a lease: no epoch advances and no worker is involved. Recording the reason even
    /// when the move is refused makes two instances that notice the same expired run agree on why it
    /// is ending; the first reason stands and a later pass adopts it.
    /// </remarks>
    /// <param name="gracePeriod">
    /// How long the graceful stop may take. A deadline passes <see cref="TimeSpan.Zero"/>: the run has
    /// had its whole lifetime and must finish as soon as the platform sees it, not get a second window.
    /// The earliest bound wins, so a deadline can tighten a finalization grace already set but no pass can
    /// extend one.
    /// </param>
    public bool TryTerminate(RunTerminationReason reason, DateTimeOffset now, TimeSpan gracePeriod)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(gracePeriod, TimeSpan.Zero);

        TerminationReason ??= reason;
        var bound = now + gracePeriod;
        GraceExpiresAt = GraceExpiresAt is { } existing && existing < bound ? existing : bound;

        if (State == AgentRunState.Pending && !TryTransition(AgentRunState.Starting, now))
        {
            return false;
        }

        return TryTransition(AgentRunState.Terminating, now);
    }

    /// <summary>
    /// Bounds the graceful window a run may take once it enters <c>Finalizing</c>, from the operator's
    /// <c>GracePeriod</c> when the command supplied one and the configured default otherwise. The bound is
    /// recorded once: a later pass adopts it rather than extending it, so an agent that never reports back
    /// cannot postpone its own deadline. SPEC §11.2
    /// (<c>Finalizing --&gt; Terminating: Done / grace expired</c>).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="gracePeriod"/> is not positive. An unbounded graceful shutdown is exactly what the
    /// deadline exists to prevent.
    /// </exception>
    public void BoundFinalizationGrace(DateTimeOffset now, TimeSpan gracePeriod)
    {
        if (gracePeriod <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(gracePeriod),
                gracePeriod,
                "A finalization grace period must be positive; an unbounded graceful shutdown is what the deadline exists to prevent.");
        }

        GraceExpiresAt ??= now + gracePeriod;
    }

    /// <summary>
    /// Completes a run whose adapter reported its result: <c>Running → Finalizing → Finished</c>, or
    /// <c>Finalizing → Finished</c> when a <c>Finalize</c> command already began the graceful path. The reported
    /// outcome is recorded, and <see cref="FinishedAt"/> is stamped by the terminal transition. Any other state, or a
    /// run whose outcome an operator already decided (<c>Killed</c>/<c>Cancelled</c>), is refused, because a late or
    /// early report must not rewrite that decision. SPEC §9.1, §11.2, §11.4, §16.5.
    /// </summary>
    public bool TryComplete(AgentRunOutcome outcome, DateTimeOffset now)
    {
        if (Outcome is AgentRunOutcome.Killed or AgentRunOutcome.Cancelled)
        {
            // An operator's outcome is final. Cancel leaves a run in Finalizing with Cancelled recorded; the
            // adapter's later exit must not rewrite that decision as Completed or Failed. SPEC §9.1, §11.2, §16.5.
            return false;
        }

        if (State is AgentRunState.Running)
        {
            if (!TryTransition(AgentRunState.Finalizing, now))
            {
                return false;
            }
        }
        else if (State is not AgentRunState.Finalizing)
        {
            return false;
        }

        SetOutcome(outcome);
        return TryTransition(AgentRunState.Finished, now);
    }

    /// <summary>
    /// Moves <c>Terminating → Finished</c> and settles the outcome. An outcome an operator command set —
    /// <c>Killed</c> from <c>Kill</c>, <c>Cancelled</c> from <c>Cancel</c> — is final. A run the platform
    /// stopped for a recorded reason takes that reason's outcome even when a command had pre-set a
    /// provisional one: <c>Finalize</c> records <c>Completed</c> when it enters <c>Finalizing</c>, and only
    /// the platform knows whether that finalization actually completed, so a deadline is
    /// <see cref="AgentRunOutcome.Lost"/> and an expired grace is <see cref="AgentRunOutcome.Failed"/>.
    /// A run whose termination nothing recorded is reported as lost rather than left without an outcome,
    /// because a finished run with no outcome is a state SPEC §11.2 does not describe. SPEC §11.2, §16.5.
    /// </summary>
    public bool TryCompleteTermination(DateTimeOffset now)
    {
        if (State != AgentRunState.Terminating || !TryTransition(AgentRunState.Finished, now))
        {
            return false;
        }

        if (Outcome is AgentRunOutcome.Killed or AgentRunOutcome.Cancelled)
        {
            return true;
        }

        Outcome = TerminationReason switch
        {
            RunTerminationReason.FinalizationGraceExpired => AgentRunOutcome.Failed,
            _ => AgentRunOutcome.Lost,
        };

        return true;
    }

    /// <summary>
    /// Moves the cleanup progress along the table in <see cref="CleanupTransitions"/>, returning
    /// <see langword="false"/> for a move the table refuses. Cleanup is independent of
    /// <see cref="State"/> and <see cref="Outcome"/>: a run can be <c>Finished</c> while cleanup is still
    /// <c>Failed</c> and retrying. SPEC §11.2, LC-13.
    /// </summary>
    /// <param name="to">The status the writer observed.</param>
    /// <param name="now">
    /// When the writer observed it. Stamped onto <see cref="CleanupCompletedAt"/> only by the move into
    /// <see cref="CleanupStatus.Succeeded"/>, because that is the instant the lag is measured to; a retry
    /// that reports <c>Failed</c> leaves the completion instant absent rather than moving it.
    /// </param>
    public bool TryAdvanceCleanup(CleanupStatus to, DateTimeOffset now)
    {
        if (!CleanupTransitions.CanTransition(CleanupStatus, to))
        {
            return false;
        }

        CleanupStatus = to;

        if (to is CleanupStatus.Succeeded)
        {
            CleanupCompletedAt = now;
        }

        return true;
    }

    /// <summary>
    /// How long cleanup took after the run finished, or <see langword="null"/> when it has not completed —
    /// never <see cref="TimeSpan.Zero"/>, which would look like an instantaneous reclaim. SPEC §16.11, §19.2.
    /// </summary>
    public TimeSpan? CleanupLag => CleanupLagBetween(FinishedAt, CleanupCompletedAt);

    /// <summary>
    /// The same measurement from the two instants, so a metric that projects the columns rather than
    /// materializing the run applies the one rule instead of a second copy of it. ADR-0037.
    /// </summary>
    public static TimeSpan? CleanupLagBetween(DateTimeOffset? finishedAt, DateTimeOffset? cleanupCompletedAt) =>
        cleanupCompletedAt is { } completed && finishedAt is { } finished && completed >= finished
            ? completed - finished
            : null;

    /// <summary>True when the run must stop and preserve results because its own deadline passed.</summary>
    public bool IsPastDeadline(DateTimeOffset now) => now >= Deadline;
}
