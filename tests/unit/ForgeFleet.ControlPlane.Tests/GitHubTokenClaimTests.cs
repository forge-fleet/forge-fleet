using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.ControlPlane.Leases;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The GitHub installation-token lifecycle at the claim boundary, end to end through the real host and real
/// PostgreSQL: a claim for a run with a repository binding carries a token, the token reaches no persisted table
/// or log line, a failed mint refuses the claim and leaves the run claimable, and a release revokes exactly once.
/// SPEC §18.1, §19, ADR-0039.
/// </summary>
public sealed class GitHubTokenClaimTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Owner = "operator-github-token";
    private const string WorkerId = Owner;

    private long _projectId;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();

        using var bootstrap = new ControlPlaneFactory(
            fixture.ConnectionString, subject: Owner, scoping: ProjectScopingOptions.NoClaim);
        using var client = bootstrap.CreateClient();

        var response = await client.PostAsync("/v1/projects", Json(new { displayName = "github token project" }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        _projectId = (await response.Content.ReadFromJsonAsync<JsonObject>())!["projectId"]!.GetValue<long>();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private ControlPlaneFactory Factory(RecordingGitHubCredentialClient github, IList<string>? logs = null) =>
        new(
            fixture.ConnectionString,
            subject: Owner,
            scoping: ProjectScopingOptions.For(_projectId, Owner),
            gitHubCredentials: github,
            logs: logs);

    private static StringContent Json(object content) =>
        new(JsonSerializer.Serialize(content), Encoding.UTF8, "application/json");

    /// <summary>
    /// Creates a task with a repository binding and then a run that names it, so a claim resolves the binding the
    /// same way production does rather than from a seeded row. The run's <c>TaskId</c> is the minted key, which is
    /// how the claim finds the revision until #72 puts the snapshot on the run. ADR-0039.
    /// </summary>
    private static async Task<long> CreateRunForRepositoryAsync(HttpClient client, long projectId)
    {
        var taskResponse = await client.PostAsync(
            $"/v1/projects/{projectId}/tasks",
            Json(new
            {
                instruction = "Open a PR that adds a health endpoint",
                repositoryUrl = "https://github.com/forge-fleet/forge-fleet",
                branch = "main",
            }));
        Assert.Equal(HttpStatusCode.Created, taskResponse.StatusCode);
        var taskId = (await taskResponse.Content.ReadFromJsonAsync<JsonObject>())!["taskId"]!.GetValue<long>();

        using var create = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    taskId = taskId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    agentId = "developer",
                    attemptId = $"attempt-{Guid.NewGuid():n}",
                }),
                Encoding.UTF8,
                "application/json"),
        };
        create.Headers.Add("Idempotency-Key", $"key-{Guid.NewGuid():n}");

        var runResponse = await client.SendAsync(create);
        Assert.Equal(HttpStatusCode.Created, runResponse.StatusCode);
        return (await runResponse.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<long>();
    }

    private static async Task RegisterWorkerAsync(HttpClient client)
    {
        var response = await client.PutAsJsonAsync($"/v1/workers/{WorkerId}", new { capabilities = Array.Empty<string>() });
        response.EnsureSuccessStatusCode();
    }

    private static Task<HttpResponseMessage> ClaimAsync(HttpClient client) =>
        client.PostAsync($"/v1/workers/{WorkerId}/leases", content: null);

    [Fact]
    public async Task Claim_carries_an_installation_token_for_the_bound_repository()
    {
        var github = new RecordingGitHubCredentialClient();
        using var factory = Factory(github);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);
        await CreateRunForRepositoryAsync(client, _projectId);

        var response = await ClaimAsync(client);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(RecordingGitHubCredentialClient.TokenValue, body!["installationToken"]!.GetValue<string>());
        Assert.NotNull(body["installationTokenExpiresAt"]);
        Assert.Equal(1, github.MintCount);
    }

    [Fact]
    public async Task The_installation_token_reaches_no_table_event_audit_row_or_log_line()
    {
        var logs = new List<string>();
        var github = new RecordingGitHubCredentialClient();
        using var factory = Factory(github, logs);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);
        await CreateRunForRepositoryAsync(client, _projectId);

        var claim = await ClaimAsync(client);
        var body = await claim.Content.ReadFromJsonAsync<JsonObject>();
        var token = body!["installationToken"]!.GetValue<string>();

        // The token is what the caller received, so a search for it can only find a leak.
        Assert.Equal(RecordingGitHubCredentialClient.TokenValue, token);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        Assert.DoesNotContain(token, await DumpTableAsync(db, "agent_runs"));
        Assert.DoesNotContain(token, await DumpTableAsync(db, "agent_events"));
        Assert.DoesNotContain(token, await DumpTableAsync(db, "audit_events"));
        Assert.DoesNotContain(token, await DumpTableAsync(db, "commands"));
        Assert.DoesNotContain(token, await DumpTableAsync(db, "leases"));
        Assert.DoesNotContain(token, await DumpTableAsync(db, "task_revisions"));

        // A host that never logged would make the log assertion vacuous, so this proves the sink was reached.
        Assert.NotEmpty(logs);
        Assert.DoesNotContain(token, string.Join('\n', logs));

        // The sealed form is recorded, so a later instance can revoke; the plaintext is not.
        var sealedValue = await db.AgentRuns.Select(r => r.GitHubTokenCiphertext).SingleAsync();
        Assert.NotNull(sealedValue);
        Assert.DoesNotContain(token, sealedValue, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_mint_refuses_the_claim_with_503_and_leaves_the_run_claimable()
    {
        var github = new RecordingGitHubCredentialClient { MintFails = true };
        using var factory = Factory(github);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);
        var runId = await CreateRunForRepositoryAsync(client, _projectId);

        var refused = await ClaimAsync(client);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("CredentialMintFailed", problem!["reason"]!.GetValue<string>());

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var run = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        Assert.Equal(Contracts.Lifecycle.AgentRunState.Pending, run.State);
        Assert.Null(run.GitHubTokenCiphertext);

        // Nothing was handed out, so the next claim may serve the same run.
        github.MintFails = false;
        var served = await ClaimAsync(client);
        Assert.Equal(HttpStatusCode.Created, served.StatusCode);
        Assert.Equal(runId, (await served.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<long>());
    }

    [Fact]
    public async Task Releasing_the_lease_revokes_the_installation_token_once()
    {
        var github = new RecordingGitHubCredentialClient();
        using var factory = Factory(github);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);
        await CreateRunForRepositoryAsync(client, _projectId);

        var claim = await (await ClaimAsync(client)).Content.ReadFromJsonAsync<JsonObject>();
        var leaseId = claim!["leaseId"]!.GetValue<long>();
        var epoch = claim["leaseEpoch"]!.GetValue<long>();
        Assert.Empty(github.Revoked);

        var release = await client.DeleteAsync($"/v1/workers/{WorkerId}/leases/{leaseId}?leaseEpoch={epoch}");

        Assert.Equal(HttpStatusCode.NoContent, release.StatusCode);
        Assert.Single(github.Revoked);
    }

    [Fact]
    public async Task A_terminal_transition_revokes_the_installation_token()
    {
        var github = new RecordingGitHubCredentialClient();
        using var factory = Factory(github);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);
        var runId = await CreateRunForRepositoryAsync(client, _projectId);

        await ClaimAsync(client);

        // A Kill is the terminal-access end; the run leaves Starting through the normal command path.
        using var command = new HttpRequestMessage(HttpMethod.Post, $"/v1/agent-runs/{runId}/commands")
        {
            Content = Json(new { type = "Kill", expectedRunVersion = 1 }),
        };
        command.Headers.Add("Idempotency-Key", $"kill-{Guid.NewGuid():n}");

        var response = await client.SendAsync(command);
        Assert.True(
            response.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());

        Assert.Single(github.Revoked);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Null((await db.AgentRuns.SingleAsync(r => r.RunId == runId)).GitHubTokenCiphertext);
    }

    [Fact]
    public async Task A_failed_revoke_keeps_the_seal_so_the_reconciler_can_retry_it()
    {
        // The transition must commit even when GitHub is unreachable — refusing a Kill for that is the "Kill waits
        // on a network" failure ADR-0026 rejects — but the row must keep claiming the token so a later pass can
        // withdraw it. Clearing it here would make the reconciler's retry query unable to select the run. ADR-0039.
        var github = new RecordingGitHubCredentialClient { RevokeFails = true };
        using var factory = Factory(github);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);
        var runId = await CreateRunForRepositoryAsync(client, _projectId);
        await ClaimAsync(client);

        using var command = new HttpRequestMessage(HttpMethod.Post, $"/v1/agent-runs/{runId}/commands")
        {
            Content = Json(new { type = "Kill", expectedRunVersion = 1 }),
        };
        command.Headers.Add("Idempotency-Key", $"kill-{Guid.NewGuid():n}");

        var response = await client.SendAsync(command);
        Assert.True(
            response.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var run = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        Assert.NotNull(run.GitHubTokenCiphertext);
        Assert.Equal(Contracts.Lifecycle.AgentRunState.Terminating, run.State);
    }

    [Fact]
    public async Task A_revoke_that_succeeds_after_a_failure_clears_the_seal_and_records_the_event()
    {
        var github = new RecordingGitHubCredentialClient { RevokeFails = true };
        using var factory = Factory(github);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);
        var runId = await CreateRunForRepositoryAsync(client, _projectId);
        await ClaimAsync(client);

        using (var firstKill = new HttpRequestMessage(HttpMethod.Post, $"/v1/agent-runs/{runId}/commands")
        {
            Content = Json(new { type = "Kill", expectedRunVersion = 1 }),
        })
        {
            firstKill.Headers.Add("Idempotency-Key", $"kill-{Guid.NewGuid():n}");
            (await client.SendAsync(firstKill)).EnsureSuccessStatusCode();
        }

        // GitHub is reachable on the second attempt; a Finish is the next terminal transition the reconciler owns.
        github.RevokeFails = false;
        await using var scope = factory.Services.CreateAsyncScope();
        var reconciler = scope.ServiceProvider.GetRequiredService<Reconciliation.IRunReconcilerStore>();
        await reconciler.ReconcileAsync(DateTimeOffset.UtcNow.AddHours(2), 100, CancellationToken.None);

        await using var verify = factory.Services.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Null((await db.AgentRuns.SingleAsync(r => r.RunId == runId)).GitHubTokenCiphertext);
        // Read the payload in memory: the point is what the row says, not how a LIKE would match it.
        var revocationPayloads = await db.AgentEvents
            .Where(e => e.RunId == runId && e.Type == Contracts.Events.AgentEventNames.CredentialRevoked)
            .Select(e => e.PayloadJson)
            .ToListAsync();
        Assert.Contains(
            revocationPayloads,
            payload => payload is not null
                && payload.Contains(Contracts.Events.CredentialRevocationScopes.GitHub, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_finalize_keeps_the_seal_so_the_later_kill_can_still_revoke()
    {
        // Finalizing keeps repository access because the agent still pushes its branch. Clearing the seal there
        // would leave the following Kill nothing to revoke — the agent's plaintext would be the only copy, and
        // nothing could withdraw it. ADR-0039.
        var github = new RecordingGitHubCredentialClient();
        using var factory = Factory(github);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);
        var runId = await CreateRunForRepositoryAsync(client, _projectId);
        var claimed = await (await ClaimAsync(client)).Content.ReadFromJsonAsync<JsonObject>();
        await ReportStartedAsync(
            client,
            runId,
            claimed!["leaseId"]!.GetValue<long>(),
            claimed["leaseEpoch"]!.GetValue<long>());

        // The start report is the only edge into Running, so a Finalize is only accepted after it. Version 2 is
        // the claim's +1 for Pending -> Starting and the report's +1 for Starting -> Running.
        await SubmitAsync(client, runId, new { type = "Finalize", expectedRunVersion = 2, gracePeriodSeconds = 120 });

        await using (var afterFinalize = factory.Services.CreateAsyncScope())
        {
            var db = afterFinalize.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            Assert.NotNull((await db.AgentRuns.SingleAsync(r => r.RunId == runId)).GitHubTokenCiphertext);
        }

        Assert.Empty(github.Revoked);

        await SubmitAsync(client, runId, new { type = "Kill", expectedRunVersion = 3 });

        Assert.Single(github.Revoked);

        await using var afterKill = factory.Services.CreateAsyncScope();
        var final = afterKill.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Null((await final.AgentRuns.SingleAsync(r => r.RunId == runId)).GitHubTokenCiphertext);
    }

    [Fact]
    public async Task A_rejected_command_leaves_the_seal_alone()
    {
        // A rejected command still reaches the persistence path, and the seal is the only handle to a live token.
        // A Finalize on a run that is still Starting is the ordinary "wrong state" rejection (422), not a
        // conflict, so it exercises the branch a stale version would skip. ADR-0039.
        var github = new RecordingGitHubCredentialClient();
        using var factory = Factory(github);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);
        var runId = await CreateRunForRepositoryAsync(client, _projectId);
        await ClaimAsync(client);

        using var finalize = new HttpRequestMessage(HttpMethod.Post, $"/v1/agent-runs/{runId}/commands")
        {
            Content = Json(new { type = "Finalize", expectedRunVersion = 1, gracePeriodSeconds = 120 }),
        };
        finalize.Headers.Add("Idempotency-Key", $"finalize-{Guid.NewGuid():n}");
        var refused = await client.SendAsync(finalize);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var run = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        Assert.Equal(Contracts.Lifecycle.AgentRunState.Starting, run.State);
        Assert.NotNull(run.GitHubTokenCiphertext);
        Assert.Empty(github.Revoked);
    }

    [Fact]
    public async Task A_failed_github_revoke_is_retried_on_a_run_already_past_its_terminal_transition()
    {
        // The isolating case: the run reaches Finished while GitHub is down, so the seal survives with no state
        // left to advance and no LLM credential to revoke. The next pass changes nothing, so its only work is the
        // GitHub retry — a pass that short-circuits on "nothing changed" would never withdraw the token.
        // ADR-0039.
        var github = new RecordingGitHubCredentialClient { RevokeFails = true };
        using var factory = Factory(github);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);
        var runId = await CreateRunForRepositoryAsync(client, _projectId);
        await ClaimAsync(client);

        await SubmitAsync(client, runId, new { type = "Kill", expectedRunVersion = 1 });

        await using var scope = factory.Services.CreateAsyncScope();
        var reconciler = scope.ServiceProvider.GetRequiredService<Reconciliation.IRunReconcilerStore>();

        // GitHub still down: Terminating -> Finished commits, the revoke fails, and the seal must survive.
        await reconciler.ReconcileAsync(DateTimeOffset.UtcNow.AddHours(2), 100, CancellationToken.None);

        await using (var midway = factory.Services.CreateAsyncScope())
        {
            var db = midway.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var run = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
            Assert.Equal(Contracts.Lifecycle.AgentRunState.Finished, run.State);
            Assert.NotNull(run.GitHubTokenCiphertext);
        }

        // GitHub is back. This pass changes no state at all; the retry is the only work it has.
        github.RevokeFails = false;
        await reconciler.ReconcileAsync(DateTimeOffset.UtcNow.AddHours(2), 100, CancellationToken.None);

        await using var verify = factory.Services.CreateAsyncScope();
        var final = verify.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Null((await final.AgentRuns.SingleAsync(r => r.RunId == runId)).GitHubTokenCiphertext);
    }

    [Fact]
    public async Task A_release_whose_revoke_fails_keeps_the_seal_so_a_reclaim_withdraws_it_first()
    {
        // Clearing on release before GitHub answers would lose the only handle: the next claim would mint a
        // second token over a live first one. ADR-0039.
        var github = new RecordingGitHubCredentialClient { RevokeFails = true };
        using var factory = Factory(github);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);
        await CreateRunForRepositoryAsync(client, _projectId);

        var claim = await (await ClaimAsync(client)).Content.ReadFromJsonAsync<JsonObject>();
        var leaseId = claim!["leaseId"]!.GetValue<long>();
        var epoch = claim["leaseEpoch"]!.GetValue<long>();

        var release = await client.DeleteAsync($"/v1/workers/{WorkerId}/leases/{leaseId}?leaseEpoch={epoch}");
        Assert.Equal(HttpStatusCode.NoContent, release.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var run = await db.AgentRuns.SingleAsync();
        Assert.NotNull(run.GitHubTokenCiphertext);

        // The next claim withdraws the stale token before minting: the failed revoke is not silently overwritten.
        github.RevokeFails = false;
        var reclaimed = await ClaimAsync(client);
        Assert.Equal(HttpStatusCode.Created, reclaimed.StatusCode);
        Assert.Equal(2, github.Revoked.Count);
    }

    private static async Task ReportStartedAsync(HttpClient client, long runId, long leaseId, long leaseEpoch)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/workers/{WorkerId}/runs/{runId}/started")
        {
            // Both are required: the report is fenced on the lease *and* the epoch, so omitting either is a 400.
            Content = Json(new { leaseId, leaseEpoch }),
        };
        var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_claim_whose_previous_token_cannot_be_withdrawn_keeps_the_seal_and_requeues()
    {
        // GitHub stays down through the re-claim: the stale token's revoke fails, and the claim must refuse
        // rather than mint a second token over the first. The seal has to survive that failure, or the live
        // token has no handle left and the platform mints over it on the next claim. ADR-0039.
        var github = new RecordingGitHubCredentialClient { RevokeFails = true };
        using var factory = Factory(github);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);
        await CreateRunForRepositoryAsync(client, _projectId);

        // First claim mints a token and releases it with GitHub down, so the seal survives the release.
        var claim = await (await ClaimAsync(client)).Content.ReadFromJsonAsync<JsonObject>();
        var leaseId = claim!["leaseId"]!.GetValue<long>();
        var epoch = claim["leaseEpoch"]!.GetValue<long>();
        var release = await client.DeleteAsync($"/v1/workers/{WorkerId}/leases/{leaseId}?leaseEpoch={epoch}");
        Assert.Equal(HttpStatusCode.NoContent, release.StatusCode);

        await using (var seeded = factory.Services.CreateAsyncScope())
        {
            var db = seeded.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            Assert.NotNull((await db.AgentRuns.SingleAsync()).GitHubTokenCiphertext);
        }

        // Still down: the re-claim cannot withdraw the stale token, so it refuses and leaves the seal alone.
        var refused = await ClaimAsync(client);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(
            CredentialFailureReasons.CredentialMintFailed,
            (await refused.Content.ReadFromJsonAsync<JsonObject>())!["reason"]!.GetValue<string>());

        await using var verify = factory.Services.CreateAsyncScope();
        var final = verify.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var run = await final.AgentRuns.SingleAsync();
        Assert.NotNull(run.GitHubTokenCiphertext);
        Assert.Equal(Contracts.Lifecycle.AgentRunState.Pending, run.State);
    }

    [Fact]
    public async Task A_host_that_cannot_revoke_keeps_the_seal_and_records_nothing()
    {
        // The disabled client answers "nothing to withdraw". Reading that as success would clear the seal and
        // append a CredentialRevoked for a token that is still live — and destroy the handle an enabled host
        // would need. A command path that cannot revoke must therefore behave like a failed revoke. ADR-0039.
        var github = new RecordingGitHubCredentialClient { RevokeFindsNothing = true };
        using var factory = Factory(github);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);
        var runId = await CreateRunForRepositoryAsync(client, _projectId);
        await ClaimAsync(client);

        await SubmitAsync(client, runId, new { type = "Kill", expectedRunVersion = 1 });

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.NotNull((await db.AgentRuns.SingleAsync(r => r.RunId == runId)).GitHubTokenCiphertext);

        // No CredentialRevoked may be written for the GitHub scope: nothing was withdrawn.
        var revocations = await db.AgentEvents
            .Where(e => e.RunId == runId && e.Type == Contracts.Events.AgentEventNames.CredentialRevoked)
            .Select(e => e.PayloadJson)
            .ToListAsync();
        Assert.DoesNotContain(
            revocations,
            payload => payload is not null
                && payload.Contains(Contracts.Events.CredentialRevocationScopes.GitHub, StringComparison.Ordinal));
    }

    private static async Task SubmitAsync(HttpClient client, long runId, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/agent-runs/{runId}/commands")
        {
            Content = Json(body),
        };
        request.Headers.Add("Idempotency-Key", $"cmd-{Guid.NewGuid():n}");
        var response = await client.SendAsync(request);
        Assert.True(
            response.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_run_with_no_repository_binding_claims_without_an_installation_token()
    {
        // The substitute reports "no binding" the way the real service does when the task names no repository.
        // The rule itself — a task id that is not a minted key, and a task with no revision, both meaning "no
        // token needed" — is asserted against the real service in GitHubCredentialSealingTests, because a
        // substitute here would only be asserting its own flag. ADR-0039.
        var github = new RecordingGitHubCredentialClient { NotRequired = true };
        using var factory = Factory(github);
        using var client = factory.CreateClient();
        await RegisterWorkerAsync(client);

        // A run whose task names no repository: the claim asks, the answer is "no token needed", and the lease is
        // granted without one. The text task id is a run created before intake minted keys, which is the one case
        // the bridge in GitHubCredentialService treats as unbound. ADR-0039.
        using var create = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = Json(new { taskId = "task-legacy", agentId = "developer", attemptId = $"attempt-{Guid.NewGuid():n}" }),
        };
        create.Headers.Add("Idempotency-Key", $"key-{Guid.NewGuid():n}");
        (await client.SendAsync(create)).EnsureSuccessStatusCode();

        var response = await ClaimAsync(client);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Null(body!["installationToken"]);
        // The claim still consulted the GitHub surface, which reported that nothing was required.
        Assert.Equal(1, github.MintCount);
    }

    /// <summary>
    /// Every column of every row in one table, as text, so a test can ask whether a token leaked anywhere rather
    /// than only into the column it expected. Read with a raw statement because the point is to search the table,
    /// not the mapped model.
    /// </summary>
    private static async Task<string> DumpTableAsync(ControlPlaneDbContext db, string table)
    {
        var rows = new List<string>();
        var connection = db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT to_jsonb(t)::text FROM control_plane.{table} t";

        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return string.Join('\n', rows);
    }
}
