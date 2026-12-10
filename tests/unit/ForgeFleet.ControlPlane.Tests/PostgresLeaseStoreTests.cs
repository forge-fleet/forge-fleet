using System.Globalization;
using System.Text.Json;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;
using ForgeFleet.ControlPlane.AgentRuns;
using ForgeFleet.ControlPlane.Leases;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Exercises leasing against real PostgreSQL, because the guarantees under test are the database's:
/// the filtered unique index on the live lease, the row locks, and the fact that the lease, the
/// transition, the epoch, and the event row share one commit. SPEC §11.3, §20.1, ADR-0021, ADR-0023.
/// </summary>
public sealed class PostgresLeaseStoreTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();

        // The run row references a project; these tests seed runs directly rather than through the
        // endpoint, so they seed the project the row is bound to. SPEC §10, ADR-0030.
        await using var db = await fixture.CreateDbContextAsync();
        _projectId = await TestProjects.SeedAsync(db);
        await TestTasks.SeedAsync(db, _projectId);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static long _projectId;

    private async Task<ControlPlaneDbContext> CreateDbContextAsync() => await fixture.CreateDbContextAsync();

    private async Task<PostgresLeaseStore> CreateStoreAsync(ILifecycleGatewayClient? gateway = null)
    {
        var db = await CreateDbContextAsync();
        return new PostgresLeaseStore(
            db,
            Options.Create(new LeaseOptions { LeaseDuration = TimeSpan.FromSeconds(60) }),
            NullLogger<PostgresLeaseStore>.Instance,
            gateway ?? new DisabledLifecycleGatewayClient());
    }

    /// <summary>Creates the run through the store's own create path, so no row is written by hand.</summary>
    private static async Task<long> CreatePendingRunAsync(ControlPlaneDbContext db, long runId, DateTimeOffset now)
    {
        var store = new PostgresAgentRunStore(db, NullLogger<PostgresAgentRunStore>.Instance);
        var result = await store.CreateAsync(
            new NewAgentRun
            {
                ProjectId = _projectId,
                TaskId = 1,
                RequirementsRevision = 1,
                AgentId = "developer",
                AttemptId = $"attempt-{runId.ToString(CultureInfo.InvariantCulture)}",
                Deadline = now.AddHours(1),
                CreatedAt = now,
                IdempotencyKey = $"create-{runId.ToString(CultureInfo.InvariantCulture)}",
                ActorId = "owner-1",
            },
            now,
            default);

        return Assert.IsType<CreateRunResult.Created>(result).Run.RunId;
    }

    [Fact]
    public async Task ClaimAndCommand_SerializeOnTheRunRow()
    {
        await using var seed = await CreateDbContextAsync();
        await CreatePendingRunAsync(seed, 1, Now);

        // The claim pauses after it has read the next per-run sequence (2) but before it inserts it.
        var pause = new PauseBeforeEventSaveInterceptor();
        var claimStore = new PostgresLeaseStore(
            new ControlPlaneDbContext(fixture.BuildOptions(pause)),
            Options.Create(new LeaseOptions { LeaseDuration = TimeSpan.FromSeconds(60) }),
            NullLogger<PostgresLeaseStore>.Instance);

        var claimTask = Task.Run(() => claimStore.ClaimAsync("worker-a", Now, CancellationToken.None));
        Task<CommandSubmission>? submissionTask = null;

        try
        {
            await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30));

            var commandLockStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var submission = new PostgresAgentRunStore(
                new ControlPlaneDbContext(fixture.BuildOptions(new RunLockStartedInterceptor(commandLockStarted))),
                NullLogger<PostgresAgentRunStore>.Instance);
            submissionTask = submission.SubmitAsync(
                new AgentCommand
                {
                    CommandId = 1,
                    RunId = 1,
                    Sequence = 0,
                    Type = AgentCommandType.ExtendBudget,
                    ActorId = "owner-1",
                    IdempotencyKey = "key-1",
                    ExpectedRunVersion = 0,
                    CreatedAt = Now,
                    ExpiresAt = Now.AddMinutes(5),
                },
                _projectId,
Now,
                default);
            await commandLockStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            pause.Resume();
        }

        // The claim commits its new version; the waiting command must then conflict before
        // persisting a command or taking any other action from the stale version.
        var claim = await claimTask;
        Assert.IsType<LeaseClaim.Granted>(claim);
        var submitted = await submissionTask;
        Assert.Equal(
            new CommandApplyResult.Conflict(CommandConflictReason.VersionMismatch),
            submitted.Acceptance!.Result);

        await using var verify = await CreateDbContextAsync();
        Assert.Equal(AgentRunState.Starting, (await verify.AgentRuns.SingleAsync(r => r.RunId == 1)).State);
        Assert.Single(await verify.Leases.ToListAsync());
        Assert.Empty(await verify.Commands.ToListAsync());

        var sequences = await verify.AgentEvents
            .Where(e => e.RunId == 1)
            .Select(e => e.Sequence)
            .OrderBy(s => s)
            .ToListAsync();
        Assert.Equal([1L, 2L], sequences);
    }

    [Fact]
    public async Task Claim_MovesPendingToStarting_AdvancesTheEpoch_AndWritesOneEvent()
    {
        await using var db = await CreateDbContextAsync();
        await CreatePendingRunAsync(db, 1, Now);
        var store = await CreateStoreAsync();

        var claim = await store.ClaimAsync("worker-a", Now, default);

        var granted = Assert.IsType<LeaseClaim.Granted>(claim);
        Assert.Equal(1, granted.Lease.RunId);
        Assert.Equal(1, granted.Lease.LeaseEpoch);
        Assert.Equal("worker-a", granted.Lease.WorkerId);
        Assert.True(SteerKey.IsWellFormed(granted.SteerKey));

        await using var verify = await CreateDbContextAsync();
        var run = await verify.AgentRuns.SingleAsync(r => r.RunId == 1);
        Assert.Equal(AgentRunState.Starting, run.State);
        Assert.Equal(1, run.LeaseEpoch);
        Assert.Equal(1, run.Version);

        var lease = await verify.Leases.SingleAsync();
        Assert.Equal(granted.Lease.LeaseId, lease.LeaseId);
        Assert.Null(lease.EndedAt);

        // Create wrote RunStarted; the claim must add exactly one RunLeased beside it.
        var leased = await verify.AgentEvents.Where(e => e.Type == "RunLeased").ToListAsync();
        var only = Assert.Single(leased);
        Assert.Equal(1, only.RunId);

        // The payload names the lease the worker was granted, not the placeholder the entity held
        // before insert: the id is drawn from the sequence before the event is written. ADR-0023.
        var payload = JsonElement.Parse(only.PayloadJson!);
        Assert.Equal(granted.Lease.LeaseId, payload.GetProperty("leaseId").GetInt64());
        Assert.NotEqual(0, payload.GetProperty("leaseId").GetInt64());
    }

    [Fact]
    public async Task ClaimMintsOrdinaryCredentialAndReclaimRevokesPreviousBeforeMintingAgain()
    {
        await using var db = await CreateDbContextAsync();
        await CreatePendingRunAsync(db, 496, Now);
        var gateway = new RecordingLifecycleGatewayClient();
        var store = await CreateStoreAsync(gateway);

        var firstClaim = await store.ClaimAsync("worker-a", Now, CancellationToken.None);
        var firstGrant = Assert.IsType<LeaseClaim.Granted>(firstClaim);
        Assert.True(SteerKey.IsWellFormed(firstGrant.SteerKey));
        Assert.Equal(["mint:attempt-496:Ordinary"], gateway.Calls);

        var reclaimed = await store.ClaimAsync("worker-b", Now.AddSeconds(61), CancellationToken.None);
        var secondGrant = Assert.IsType<LeaseClaim.Granted>(reclaimed);
        Assert.True(SteerKey.IsWellFormed(secondGrant.SteerKey));
        Assert.NotEqual(firstGrant.SteerKey, secondGrant.SteerKey);
        Assert.Equal(
            [
                "mint:attempt-496:Ordinary",
                "revoke:attempt-496:all",
                "mint:attempt-496:Ordinary",
            ],
            gateway.Calls);
    }

    [Fact]
    public async Task ClaimCredentialFailureIsDistinctAndLeavesNoUsableLease()
    {
        await using var db = await CreateDbContextAsync();
        await CreatePendingRunAsync(db, 4127, Now);
        var gateway = new RecordingLifecycleGatewayClient { MintResult = null };
        var store = await CreateStoreAsync(gateway);

        var claim = await store.ClaimAsync("worker-a", Now, CancellationToken.None);

        Assert.IsType<LeaseClaim.CredentialFailure>(claim);
        Assert.Equal(["mint:attempt-4127:Ordinary"], gateway.Calls);
        await using var verify = await CreateDbContextAsync();
        Assert.Equal(AgentRunState.Pending, (await verify.AgentRuns.SingleAsync()).State);
        Assert.Empty(await verify.Leases.Where(l => l.EndedAt == null).ToListAsync());
        Assert.DoesNotContain(
            await verify.AgentEvents.ToListAsync(),
            agentEvent => agentEvent.Type == ForgeFleet.Contracts.Events.AgentEventNames.CredentialRevoked);
    }

    [Fact]
    public async Task ClaimFailedCredentialWithdrawalDoesNotAppendCredentialRevokedEvent()
    {
        await using var db = await CreateDbContextAsync();
        await CreatePendingRunAsync(db, 4798, Now);
        var gateway = new RecordingLifecycleGatewayClient();
        var store = await CreateStoreAsync(gateway);
        Assert.IsType<LeaseClaim.Granted>(await store.ClaimAsync("worker-a", Now, default));
        gateway.RevokeResult = false;

        var failedClaim = await store.ClaimAsync("worker-b", Now.AddSeconds(61), default);

        Assert.IsType<LeaseClaim.CredentialFailure>(failedClaim);
        Assert.Equal(
            [
                "mint:attempt-4798:Ordinary",
                "revoke:attempt-4798:all",
            ],
            gateway.Calls);
        await using var verify = await CreateDbContextAsync();
        Assert.DoesNotContain(
            await verify.AgentEvents.ToListAsync(),
            agentEvent => agentEvent.Type == ForgeFleet.Contracts.Events.AgentEventNames.CredentialRevoked);
    }

    [Fact]
    public async Task Claim_ReclaimRevokeThrowingUnavailableIsA503AndRequeuesRatherThanA500()
    {
        // A Gateway answering 5xx makes the client throw LifecycleGatewayUnavailableException. That must
        // be caught as "unavailable" and requeue the run, not escape as a 500 that strands the committed
        // lease. ADR-0026.
        await using var db = await CreateDbContextAsync();
        var createdRunId = await CreatePendingRunAsync(db, 877, Now);
        var gateway = new RecordingLifecycleGatewayClient();
        var store = await CreateStoreAsync(gateway);
        Assert.IsType<LeaseClaim.Granted>(await store.ClaimAsync("worker-a", Now, default));
        gateway.RevokeThrows = new LifecycleGatewayUnavailableException("gateway 503");

        var failedClaim = await store.ClaimAsync("worker-b", Now.AddSeconds(61), default);

        Assert.IsType<LeaseClaim.CredentialFailure>(failedClaim);
        await using var verify = await CreateDbContextAsync();
        Assert.Equal(
            AgentRunState.Pending,
            (await verify.AgentRuns.SingleAsync(r => r.RunId == createdRunId)).State);
        Assert.NotNull((await verify.Leases.OrderByDescending(l => l.ExpiresAt).FirstAsync()).EndedAt);
    }

    [Fact]
    public async Task Claim_WithNothingPending_IsNoContentRatherThanAnError()
    {
        var store = await CreateStoreAsync();

        var claim = await store.ClaimAsync("worker-a", Now, default);

        Assert.IsType<LeaseClaim.NothingAvailable>(claim);
    }

    [Fact]
    public async Task Claim_RefusesARunWhoseDeadlineHasPassed()
    {
        // The reconciler will end an expired run; a claim that served it would start work the platform must
        // then stop, so the claim filters it out rather than racing the sweep for it. SPEC §3, §11.2.
        await using var db = await CreateDbContextAsync();
        var created = await CreatePendingRunAsync(db, 5279, Now);
        var record = await db.AgentRuns.SingleAsync(r => r.RunId == created);
        record.Deadline = Now.AddSeconds(-1);
        await db.SaveChangesAsync();

        var store = await CreateStoreAsync();
        var claim = await store.ClaimAsync("worker-a", Now, default);

        Assert.IsType<LeaseClaim.NothingAvailable>(claim);
    }

    [Fact]
    public async Task Claim_ForcedEventFailure_LeavesNoLeaseNoTransitionAndNoEpochAdvance()
    {
        await using (var setup = await CreateDbContextAsync())
        {
            await setup.Database.ExecuteSqlRawAsync(
                """
                CREATE FUNCTION control_plane.reject_forced_lease_event() RETURNS trigger AS $$
                BEGIN
                    IF NEW."Type" = 'RunLeased' THEN
                        RAISE EXCEPTION 'forced lease event failure';
                    END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER reject_forced_lease_event
                    BEFORE INSERT ON control_plane.agent_events
                    FOR EACH ROW EXECUTE FUNCTION control_plane.reject_forced_lease_event();
                """);
        }

        try
        {
            await using var db = await CreateDbContextAsync();
            await CreatePendingRunAsync(db, 1, Now);
            var store = await CreateStoreAsync();

            var failure = await Assert.ThrowsAnyAsync<Exception>(() => store.ClaimAsync("worker-a", Now, default));
            Assert.Contains("forced lease event failure", failure.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            await using var cleanup = await CreateDbContextAsync();
            await cleanup.Database.ExecuteSqlRawAsync(
                """
                DROP TRIGGER IF EXISTS reject_forced_lease_event ON control_plane.agent_events;
                DROP FUNCTION IF EXISTS control_plane.reject_forced_lease_event();
                """);
        }

        await using var verify = await CreateDbContextAsync();
        var run = await verify.AgentRuns.SingleAsync(r => r.RunId == 1);
        Assert.Equal(AgentRunState.Pending, run.State);
        Assert.Equal(0, run.LeaseEpoch);
        Assert.Empty(await verify.Leases.ToListAsync());
        Assert.Empty(await verify.AgentEvents.Where(e => e.Type == "RunLeased").ToListAsync());
    }

    [Fact]
    public async Task TwoRacingClaims_YieldOneLeaseOneEpochAdvance_AndOneNoContent()
    {
        await using var db = await CreateDbContextAsync();
        await CreatePendingRunAsync(db, 1, Now);

        var first = await CreateStoreAsync();
        var second = await CreateStoreAsync();

        var results = await Task.WhenAll(
            first.ClaimAsync("worker-a", Now, default),
            second.ClaimAsync("worker-b", Now, default));

        Assert.Single(results.OfType<LeaseClaim.Granted>());
        Assert.Single(results.OfType<LeaseClaim.NothingAvailable>());

        await using var verify = await CreateDbContextAsync();
        var lease = await verify.Leases.SingleAsync();
        Assert.Null(lease.EndedAt);

        var run = await verify.AgentRuns.SingleAsync();
        Assert.Equal(AgentRunState.Starting, run.State);
        Assert.Equal(1, run.LeaseEpoch);
        Assert.Single(await verify.AgentEvents.Where(e => e.Type == "RunLeased").ToListAsync());
    }

    [Fact]
    public async Task Heartbeat_FromTheOwner_ExtendsTheExpiry_WithoutMovingTheRun()
    {
        await using var db = await CreateDbContextAsync();
        await CreatePendingRunAsync(db, 1, Now);
        var store = await CreateStoreAsync();
        var granted = Assert.IsType<LeaseClaim.Granted>(await store.ClaimAsync("worker-a", Now, default)).Lease;

        var later = Now.AddSeconds(30);
        var beat = await store.HeartbeatAsync("worker-a", granted.LeaseId, granted.LeaseEpoch, later, default);

        Assert.Equal(LeaseFence.Accepted, beat.Fence);
        Assert.NotNull(beat.Lease);
        Assert.Equal(later.AddSeconds(60), beat.Lease.ExpiresAt);
        Assert.Equal(later, beat.Lease.HeartbeatAt);
        Assert.Equal(granted.LeaseEpoch, beat.Lease.LeaseEpoch);

        await using var verify = await CreateDbContextAsync();
        var run = await verify.AgentRuns.SingleAsync();
        Assert.Equal(AgentRunState.Starting, run.State);
        Assert.Equal(Now.AddSeconds(90), (await verify.Leases.SingleAsync()).ExpiresAt);
    }

    [Fact]
    public async Task Heartbeat_FromAnotherWorker_IsRefused_AndDoesNotExtendTheLease()
    {
        await using var db = await CreateDbContextAsync();
        await CreatePendingRunAsync(db, 1, Now);
        var store = await CreateStoreAsync();
        var granted = Assert.IsType<LeaseClaim.Granted>(await store.ClaimAsync("worker-a", Now, default)).Lease;

        var beat = await store.HeartbeatAsync("worker-b", granted.LeaseId, granted.LeaseEpoch, Now.AddSeconds(10), default);

        Assert.Equal(LeaseFence.WrongWorker, beat.Fence);
        Assert.Null(beat.Lease);

        await using var verify = await CreateDbContextAsync();
        Assert.Equal(Now.AddSeconds(60), (await verify.Leases.SingleAsync()).ExpiresAt);
    }

    [Fact]
    public async Task Heartbeat_WithAStaleEpoch_IsRefused_AndDoesNotExtendTheLease()
    {
        await using var db = await CreateDbContextAsync();
        await CreatePendingRunAsync(db, 1, Now);
        var store = await CreateStoreAsync();
        var granted = Assert.IsType<LeaseClaim.Granted>(await store.ClaimAsync("worker-a", Now, default)).Lease;

        var beat = await store.HeartbeatAsync(
            "worker-a",
            granted.LeaseId,
            granted.LeaseEpoch - 1,
            Now.AddSeconds(10),
            default);

        Assert.Equal(LeaseFence.StaleEpoch, beat.Fence);

        await using var verify = await CreateDbContextAsync();
        Assert.Equal(Now.AddSeconds(60), (await verify.Leases.SingleAsync()).ExpiresAt);
    }

    [Fact]
    public async Task AnExpiredLease_MakesTheRunClaimableAgain_AtAHigherEpoch_AndTheOldEpochIsRejected()
    {
        await using var db = await CreateDbContextAsync();
        await CreatePendingRunAsync(db, 1, Now);
        var store = await CreateStoreAsync();
        var first = Assert.IsType<LeaseClaim.Granted>(await store.ClaimAsync("worker-a", Now, default)).Lease;

        // Past the 60-second lease with no heartbeat, so the holder is presumed gone. SPEC §11.3.
        var afterExpiry = Now.AddSeconds(61);
        var second = Assert.IsType<LeaseClaim.Granted>(
            await store.ClaimAsync("worker-b", afterExpiry, default)).Lease;

        Assert.Equal(first.RunId, second.RunId);
        Assert.Equal(first.LeaseEpoch + 1, second.LeaseEpoch);
        Assert.Equal("worker-b", second.WorkerId);

        // A late write from the old epoch is the case the fence exists for: it must be refused even
        // though the old worker still believes it owns the lease. Removing CheckWrite fails this.
        var lateBeat = await store.HeartbeatAsync(
            "worker-a",
            first.LeaseId,
            first.LeaseEpoch,
            afterExpiry.AddSeconds(1),
            default);
        Assert.Equal(LeaseFence.StaleEpoch, lateBeat.Fence);

        var lateRelease = await store.ReleaseAsync(
            "worker-a",
            first.LeaseId,
            first.LeaseEpoch,
            afterExpiry.AddSeconds(1),
            default);
        Assert.Equal(LeaseReleaseOutcome.StaleEpoch, lateRelease.Outcome);

        await using var verify = await CreateDbContextAsync();
        var run = await verify.AgentRuns.SingleAsync();
        Assert.Equal(AgentRunState.Starting, run.State);
        Assert.Equal(2, run.LeaseEpoch);

        var old = await verify.Leases.SingleAsync(l => l.LeaseId == first.LeaseId);
        Assert.Equal(Now.AddSeconds(60), old.EndedAt);
        Assert.Null((await verify.Leases.SingleAsync(l => l.LeaseId == second.LeaseId)).EndedAt);
    }

    [Fact]
    public async Task ReleasingALeaseBeforeAnyWork_ReturnsTheRunToTheQueue_AndItIsClaimableAtOnce()
    {
        await using var db = await CreateDbContextAsync();
        await CreatePendingRunAsync(db, 1, Now);
        var store = await CreateStoreAsync();
        var first = Assert.IsType<LeaseClaim.Granted>(await store.ClaimAsync("worker-a", Now, default)).Lease;

        var release = await store.ReleaseAsync("worker-a", first.LeaseId, first.LeaseEpoch, Now.AddSeconds(5), default);

        Assert.Equal(LeaseReleaseOutcome.Released, release.Outcome);

        await using (var verify = await CreateDbContextAsync())
        {
            var run = await verify.AgentRuns.SingleAsync();
            Assert.Equal(AgentRunState.Pending, run.State);
            Assert.Equal(Now.AddSeconds(5), (await verify.Leases.SingleAsync()).EndedAt);
        }

        // No expiry wait: the released lease no longer blocks the run. SPEC §11.3.
        var second = Assert.IsType<LeaseClaim.Granted>(
            await store.ClaimAsync("worker-b", Now.AddSeconds(6), default)).Lease;
        Assert.Equal(first.LeaseEpoch + 1, second.LeaseEpoch);
    }

    [Fact]
    public async Task ReleasingTwice_IsIdempotent_ForTheOwner()
    {
        await using var db = await CreateDbContextAsync();
        await CreatePendingRunAsync(db, 1, Now);
        var store = await CreateStoreAsync();
        var granted = Assert.IsType<LeaseClaim.Granted>(await store.ClaimAsync("worker-a", Now, default)).Lease;

        await store.ReleaseAsync("worker-a", granted.LeaseId, granted.LeaseEpoch, Now.AddSeconds(1), default);
        var again = await store.ReleaseAsync("worker-a", granted.LeaseId, granted.LeaseEpoch, Now.AddSeconds(2), default);

        Assert.Equal(LeaseReleaseOutcome.AlreadyEnded, again.Outcome);
    }

    [Fact]
    public async Task Release_FromAnotherWorker_IsRefused_AndLeavesTheLeaseLive()
    {
        await using var db = await CreateDbContextAsync();
        await CreatePendingRunAsync(db, 1, Now);
        var store = await CreateStoreAsync();
        var granted = Assert.IsType<LeaseClaim.Granted>(await store.ClaimAsync("worker-a", Now, default)).Lease;

        var result = await store.ReleaseAsync("worker-b", granted.LeaseId, granted.LeaseEpoch, Now.AddSeconds(1), default);

        Assert.Equal(LeaseReleaseOutcome.WrongWorker, result.Outcome);

        await using var verify = await CreateDbContextAsync();
        Assert.Null((await verify.Leases.SingleAsync()).EndedAt);
        Assert.Equal(AgentRunState.Starting, (await verify.AgentRuns.SingleAsync()).State);
    }

    [Fact]
    public async Task Release_OfAnUnknownLease_IsReportedAsNotFound()
    {
        var store = await CreateStoreAsync();

        var result = await store.ReleaseAsync("worker-a", 466, 1, Now, default);

        Assert.Equal(LeaseReleaseOutcome.LeaseNotFound, result.Outcome);
    }

    [Fact]
    public async Task Claim_DoesNotTakeARunWhoseLeaseIsStillLive()
    {
        await using var db = await CreateDbContextAsync();
        await CreatePendingRunAsync(db, 1, Now);
        var store = await CreateStoreAsync();

        await store.ClaimAsync("worker-a", Now, default);
        var second = await store.ClaimAsync("worker-b", Now.AddSeconds(30), default);

        Assert.IsType<LeaseClaim.NothingAvailable>(second);
    }
}
