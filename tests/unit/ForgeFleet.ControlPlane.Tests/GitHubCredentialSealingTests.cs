using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.GitHub;
using ForgeFleet.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The Control Plane's side of the sealed token: it seals what it minted, opens exactly what it sealed, and reports an
/// envelope it cannot open instead of throwing at a caller that must not crash on one bad row. It owns no
/// transaction, so a store fake is not needed to reach the broker. ADR-0039.
/// </summary>
public sealed class GitHubCredentialSealingTests
{
    private static readonly string Key = Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());

    [Fact]
    public async Task A_minted_token_is_returned_once_and_stored_only_sealed()
    {
        var broker = new FakeBroker();
        var service = Service(broker, Key);

        var outcome = await service.MintAsync("1", CancellationToken.None);

        var minted = Assert.IsType<GitHubCredentialOutcome.Minted>(outcome);
        Assert.Equal(FakeBroker.Token, minted.Token);
        Assert.DoesNotContain(FakeBroker.Token, minted.Sealed.Ciphertext, StringComparison.Ordinal);
        Assert.True(SealedCredential.TryOpen(minted.Sealed.Ciphertext, Convert.FromBase64String(Key), out var opened));
        Assert.Equal(FakeBroker.Token, opened);
    }

    [Fact]
    public async Task A_sealed_token_is_opened_to_revoke_and_the_plaintext_reaches_the_broker()
    {
        var broker = new FakeBroker();
        var service = Service(broker, Key);
        var minted = Assert.IsType<GitHubCredentialOutcome.Minted>(
            await service.MintAsync("1", CancellationToken.None));

        var outcome = await service.RevokeAsync(minted.Sealed, CancellationToken.None);

        Assert.IsType<GitHubCredentialOutcome.Revoked>(outcome);
        Assert.Equal([FakeBroker.Token], broker.Revoked);
    }

    [Fact]
    public async Task An_envelope_another_key_sealed_is_reported_unrecoverable_rather_than_thrown()
    {
        var broker = new FakeBroker();
        var sealedByAnotherKey = new GitHubInstallationCredential(
            SealedCredential.Seal(FakeBroker.Token, Enumerable.Repeat((byte)9, 32).ToArray()),
            DateTimeOffset.UtcNow.AddHours(1));

        var outcome = await Service(broker, Key).RevokeAsync(sealedByAnotherKey, CancellationToken.None);

        Assert.IsType<GitHubCredentialOutcome.Unrecoverable>(outcome);
        Assert.Empty(broker.Revoked);
    }

    [Fact]
    public async Task A_disabled_service_mints_nothing_and_revokes_nothing()
    {
        var broker = new FakeBroker();
        var service = Service(broker, sealingKey: null, enabled: false);

        Assert.IsType<GitHubCredentialOutcome.NotRequired>(await service.MintAsync("1", CancellationToken.None));
        Assert.IsType<GitHubCredentialOutcome.NothingToRevoke>(await service.RevokeAsync(null, CancellationToken.None));
        Assert.Equal(0, broker.MintCount);
    }

    [Fact]
    public async Task A_task_that_names_no_repository_mints_nothing()
    {
        // The production lookup returns null for a task with no revision — a run created before intake minted keys.
        // This is the rule the HTTP test cannot reach because it substitutes the whole client. ADR-0039.
        var broker = new FakeBroker();
        var service = Service(broker, Key, repositoryUrl: null);

        var outcome = await service.MintAsync("task-legacy", CancellationToken.None);

        Assert.IsType<GitHubCredentialOutcome.NotRequired>(outcome);
        Assert.Equal(0, broker.MintCount);
    }

    [Fact]
    public async Task A_repository_url_this_platform_cannot_scope_is_a_failed_mint()
    {
        // An SSH clone URL names a repository, but not in a form the installation-token API accepts. Guessing at a
        // name would scope the token to a different repository, so the mint is refused. SPEC §18.1.
        var broker = new FakeBroker();
        var service = Service(broker, Key, repositoryUrl: "git@github.com:forge-fleet/forge-fleet.git");

        var outcome = await service.MintAsync("1", CancellationToken.None);

        Assert.IsType<GitHubCredentialOutcome.Failed>(outcome);
        Assert.Equal(0, broker.MintCount);
    }

    [Fact]
    public async Task A_rejected_private_key_is_a_failed_mint_rather_than_an_escaped_exception()
    {
        // A rejected key is a configuration fault. If it escaped, the claim would answer 500 and leave the run
        // committed Starting with no requeue — the failure mode the abandon path exists to prevent. SPEC §19.
        var broker = new FakeBroker { MintThrows = new PrivateKeyRejectedException("The key is unusable.") };
        var service = Service(broker, Key);

        var outcome = await service.MintAsync("1", CancellationToken.None);

        Assert.IsType<GitHubCredentialOutcome.Failed>(outcome);
    }

    [Fact]
    public async Task Rendering_a_minted_outcome_does_not_print_the_token()
    {
        // A record's generated ToString() would include Token, and an assertion failure or a debug log renders it.
        var broker = new FakeBroker();
        var minted = Assert.IsType<GitHubCredentialOutcome.Minted>(
            await Service(broker, Key).MintAsync("1", CancellationToken.None));

        Assert.DoesNotContain(FakeBroker.Token, minted.ToString(), StringComparison.Ordinal);
        Assert.Contains("expires=", minted.ToString(), StringComparison.Ordinal);
    }

    private static GitHubCredentialService Service(
        FakeBroker broker,
        string? sealingKey,
        bool enabled = true,
        string? repositoryUrl = "https://github.com/forge-fleet/forge-fleet")
    {
        // The service reads the task's repository from a database context, and these tests reach only the seal and the
        // broker, so the context is never queried — a disconnected one is enough to construct the service.
        var db = new Persistence.ControlPlaneDbContext(
            new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Persistence.ControlPlaneDbContext>()
                .UseNpgsql("Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=1")
                .Options);

        return new GitHubCredentialService(
            db,
            broker,
            Options.Create(new GitHubIntegrationOptions { Enabled = enabled, TokenSealingKey = sealingKey }),
            NullLogger<GitHubCredentialService>.Instance,
            // These tests exercise the seal, the broker, and the repository-shape decision, so the lookup is
            // supplied rather than reached: the SQL it runs is covered by the claim tests against real PostgreSQL.
            (_, _) => Task.FromResult(repositoryUrl));
    }

    private sealed class FakeBroker : IGitHubTokenBroker
    {
        public const string Token = "ghs_minted_for_the_test";

        public List<string> Revoked { get; } = [];

        public int MintCount { get; private set; }

        /// <summary>When set, a mint throws it, so a caller's failure handling can be asserted.</summary>
        public Exception? MintThrows { get; init; }

        public Task<InstallationToken> MintAttemptTokenAsync(GitHubRepositoryReference repository, CancellationToken cancellationToken)
        {
            MintCount++;

            if (MintThrows is not null)
            {
                return Task.FromException<InstallationToken>(MintThrows);
            }

            return Task.FromResult(new InstallationToken
            {
                Token = Token,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                RepositoryNames = [repository.Name],
                Permissions = GitHubTokenBroker.AttemptPermissions,
            });
        }

        public Task<InstallationToken> MintAsync(
            IReadOnlyCollection<string> repositories,
            IReadOnlyCollection<GitHubPermission>? permissions,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("The Control Plane mints attempt tokens, not explicit scopes.");

        public Task<InstallationTokenRevocation> RevokeAsync(string token, CancellationToken cancellationToken)
        {
            Revoked.Add(token);
            return Task.FromResult<InstallationTokenRevocation>(new InstallationTokenRevocation.Revoked());
        }
    }
}
