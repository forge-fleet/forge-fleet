using ForgeFleet.Contracts.Audit;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.AspNetCore.Http;

namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// Writes the authorization decisions the pipeline reached. One implementation because the refusal path
/// and the allow path must agree about what a decision row says; a refusal commits on its own, while an
/// allow is committed by the handler's own transaction. SPEC §9.1, §10, LC-08.
/// </summary>
public sealed class PostgresAuthorizationAudit(
    IAuditStore audit,
    IProjectStore projects,
    TimeProvider timeProvider) : IAuthorizationAudit
{
    /// <summary>
    /// The bound on a refusal write. It is server-side rather than the request's token because the caller
    /// must not be able to cancel the record of its own refusal by disconnecting. LC-08.
    /// </summary>
    private static readonly TimeSpan RefusalWriteTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The request slot the allowed verdict travels in, from middleware to handler.</summary>
    private static readonly object AllowanceKey = new();

    public async Task RecordRefusalAsync(
        System.Security.Claims.ClaimsPrincipal user,
        string? capability,
        string reason,
        AuditTarget target)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(target);

        using var timeout = new CancellationTokenSource(RefusalWriteTimeout);
        var cancellationToken = timeout.Token;
        var actorId = OperatorIdentity.ActorIdOf(user);

        await audit.RecordAsync(
            new NewAuditEvent
            {
                // The project is proved, not parsed: a claim is a request and ownership is the grant, so a
                // row is filed under a project only when the caller owns it (ADR-0030). A refusal that
                // happens before ownership can be proved is recorded with no project rather than under a
                // claim the caller might not hold.
                ProjectId = await ResolveOwnedProjectAsync(user, actorId, cancellationToken),
                ActorId = actorId,
                Capability = capability,
                Decision = AuditDecision.Refused,
                Target = target,
                Reason = reason,
                OccurredAt = timeProvider.GetUtcNow(),
            },
            cancellationToken);
    }

    public void StageAllowance(HttpContext context, AuditAllowance allowance)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(allowance);

        context.Items[AllowanceKey] = allowance;
    }

    public AuditAllowance? ReadAllowance(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.Items.TryGetValue(AllowanceKey, out var value) ? value as AuditAllowance : null;
    }

    /// <summary>
    /// The project the actor owns and its token names, or <see langword="null"/> when the token names none,
    /// more than one, or one it does not own. Never throws for a bad claim: a refusal still has to be
    /// recorded.
    /// </summary>
    private async Task<long?> ResolveOwnedProjectAsync(
        System.Security.Claims.ClaimsPrincipal user,
        string? actorId,
        CancellationToken cancellationToken)
    {
        if (actorId is null)
        {
            return null;
        }

        if (!ProjectIdentity.TryParseClaim(user, out var projectId))
        {
            return null;
        }

        var project = await projects.FindOwnedAsync(projectId, actorId, cancellationToken);
        return project?.ProjectId;
    }
}
