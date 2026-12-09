using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane.GitHub;

/// <summary>
/// The Control Plane's use of the GitHub token broker: resolve the run's repository, mint a token with the
/// attempt's least permissions, seal it, and open a sealed token to revoke it.
/// </summary>
/// <remarks>
/// The plaintext exists only inside these methods: <see cref="MintAsync"/> returns it once to the response
/// that minted it, and nothing else in the process holds it. The run row keeps a
/// <see cref="GitHubInstallationCredential"/>, which any instance can open to revoke and no database reader can use as a
/// credential — GitHub has no revoke-by-handle call, so the sealed copy is the only way a release, a
/// <c>Kill</c>, or the deadline reconciler ends access before the token's own hour is up. ADR-0039.
/// <para>
/// This type is the seal-and-call layer and nothing more: it mints, opens, and revokes, and it never commits a
/// row. The caller owns every transaction — a store opens, saves, and commits the sealed columns around these
/// calls — because the unit of work belongs with the run row the caller already holds, and because the
/// helpers <see cref="SealedTokenOf"/> and <see cref="ClearSealedToken"/> are used inside the caller's own save
/// rather than opened here. Minting and revoking run outside any lock: an HTTP call to GitHub must not extend
/// how long a run row is held. ADR-0011, ADR-0026, ADR-0039.
/// </para>
/// </remarks>
public sealed class GitHubCredentialService(
    ControlPlaneDbContext db,
    IGitHubTokenBroker broker,
    IOptions<GitHubIntegrationOptions> options,
    ILogger<GitHubCredentialService> logger,
    Func<string, CancellationToken, Task<string?>>? repositoryUrlOf = null)
{
    /// <summary>Whether this host is configured to mint. A host without App credentials mints nothing.</summary>
    public bool Enabled => options.Value.Enabled;

    /// <summary>
    /// Mints a token for the repository the run's task names, sealed and ready to persist.
    /// </summary>
    /// <remarks>
    /// The repository URL currently lives on the task revision rather than on the run, because binding a run
    /// to a revision snapshot is issue #72. Until that lands, the run's <c>TaskId</c> is resolved to the task's
    /// current revision here; a task id that is not a minted key names no revision, so the run needs no token.
    /// That is a bridge, not the final shape: when #72 puts the snapshot on the run this lookup disappears.
    /// </remarks>
    public async Task<GitHubCredentialOutcome> MintAsync(string taskId, CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return new GitHubCredentialOutcome.NotRequired();
        }

        var repositoryUrl = await (repositoryUrlOf ?? ReadRepositoryUrlAsync)(taskId, cancellationToken);

        if (repositoryUrl is null)
        {
            return new GitHubCredentialOutcome.NotRequired();
        }

        if (GitHubRepositoryReference.Parse(repositoryUrl) is not { } repository)
        {
            return new GitHubCredentialOutcome.Failed(
                "The task's repository URL is not a canonical GitHub repository reference, so a scoped token cannot be minted.");
        }

        if (ReadKey() is not { } key)
        {
            return new GitHubCredentialOutcome.Failed("The GitHub token sealing key is missing or the wrong length.");
        }

        try
        {
            var token = await broker.MintAttemptTokenAsync(repository, cancellationToken);
            return new GitHubCredentialOutcome.Minted(
                token.Token,
                new GitHubInstallationCredential(SealedCredential.Seal(token.Token, key), token.ExpiresAt));
        }
        catch (Exception ex) when (ex is GitHubIntegrationException
            or PrivateKeyRejectedException
            or HttpRequestException
            || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // A rejected key is caught here too, and deliberately: it is a configuration fault, not a caller
            // error, so it must become the documented 503 and a requeue rather than a 500 escaping the claim.
            // The reason is safe to log; a request body or a credential is not. SPEC §18.1, SPEC §19.
            logger.LogWarning(ex, "Could not mint a GitHub installation token for task {TaskId}.", taskId);
            return new GitHubCredentialOutcome.Failed("The GitHub installation token could not be minted.");
        }
    }

    /// <summary>
    /// Withdraws <paramref name="sealedToken"/>. The plaintext is opened here, handed to GitHub, and dropped.
    /// </summary>
    public async Task<GitHubCredentialOutcome> RevokeAsync(
        GitHubInstallationCredential? sealedToken,
        CancellationToken cancellationToken)
    {
        if (sealedToken is null)
        {
            return new GitHubCredentialOutcome.NothingToRevoke();
        }

        if (ReadKey() is not { } key)
        {
            return new GitHubCredentialOutcome.Unrecoverable(
                "The GitHub token sealing key is missing or the wrong length, so the sealed token cannot be opened.");
        }

        if (!SealedCredential.TryOpen(sealedToken.Ciphertext, key, out var token) || token is null)
        {
            return new GitHubCredentialOutcome.Unrecoverable(
                "The sealed GitHub token could not be opened; it will lapse at its own expiry.");
        }

        var outcome = await broker.RevokeAsync(token, cancellationToken);
        return outcome switch
        {
            InstallationTokenRevocation.Revoked => new GitHubCredentialOutcome.Revoked(GitHubStillAcceptedIt: true),
            InstallationTokenRevocation.AlreadyInvalid => new GitHubCredentialOutcome.Revoked(GitHubStillAcceptedIt: false),
            InstallationTokenRevocation.Unavailable unavailable => new GitHubCredentialOutcome.RevokeFailed(unavailable.Detail),
            var other => throw new InvalidOperationException($"Unhandled revoke result {other.GetType().Name}."),
        };
    }

    /// <summary>
    /// The sealed token a run row carries, or <see langword="null"/> when it holds none. Bundled so a caller
    /// does not reassemble a credential from two nullable columns.
    /// </summary>
    public static GitHubInstallationCredential? SealedTokenOf(AgentRunRecord record) =>
        record.GitHubTokenCiphertext is null || record.GitHubTokenExpiresAt is not { } expiresAt
            ? null
            : new GitHubInstallationCredential(record.GitHubTokenCiphertext, expiresAt);

    /// <summary>Clears the two sealed-token columns on a tracked row. The caller commits; this only mutates.</summary>
    public static void ClearSealedToken(AgentRunRecord record)
    {
        record.GitHubTokenCiphertext = null;
        record.GitHubTokenExpiresAt = null;
    }

    /// <summary>
    /// The repository URL the run's task names: its highest requirements revision. A task id that is not a minted key
    /// names no revision, and a run created before intake minted keys is one such run. ADR-0039.
    /// </summary>
    private async Task<string?> ReadRepositoryUrlAsync(string taskId, CancellationToken cancellationToken)
    {
        if (!long.TryParse(
                taskId,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var mintedTaskId))
        {
            return null;
        }

        return await db.TaskRevisions
            .AsNoTracking()
            .Where(revision => revision.TaskId == mintedTaskId)
            .OrderByDescending(revision => revision.RequirementsRevision)
            .Select(revision => revision.RepositoryUrl)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private byte[]? ReadKey() => GitHubIntegrationOptions.ReadSealingKey(options.Value.TokenSealingKey);
}
