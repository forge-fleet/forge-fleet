using ForgeFleet.Contracts.Audit;

namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// Records an authorization decision the pipeline made before a handler could run: the refusal itself,
/// and the allowance a mutating handler then commits with its change. One seam because a refusal has no
/// handler transaction to join while an allow must join one, and a second writer would drift from the
/// first. SPEC §9.1, §10, LC-08.
/// </summary>
/// <remarks>
/// The project on a refusal is resolved best-effort: a token that names a project the caller owns yields
/// that project, and a refusal that happened before ownership could be proved is recorded with no project
/// — it is still the actor's row, and inventing a project from an unproved claim would file one tenant's
/// refusal under another's visibility (ADR-0030).
/// </remarks>
public interface IAuthorizationAudit
{
    /// <summary>
    /// Writes one refusal row and commits it on its own. The row survives the request because the handler
    /// it refused never ran, so there is no work-in-progress to roll back. SPEC §9.1, LC-08.
    /// </summary>
    /// <remarks>
    /// It takes no cancellation token on purpose. A refusal is written for a caller that is about to be
    /// told "no", so a token the caller owns would let it suppress the record of its own refusal by
    /// dropping the connection — the one place the subject of an audit could delete it. The write is
    /// bounded by a short server-side timeout instead, which the caller cannot influence. LC-08.
    /// </remarks>
    Task RecordRefusalAsync(
        System.Security.Claims.ClaimsPrincipal user,
        string? capability,
        string reason,
        AuditTarget target);

    /// <summary>
    /// Stashes the allowed verdict on the request, where the mutating handler reads it. Staging rather than
    /// storing it on a singleton is deliberate: a singleton would be shared by every in-flight request on
    /// the instance, which is the in-process state [AGENTS.md](../../../../AGENTS.md) forbids.
    /// </summary>
    void StageAllowance(HttpContext context, AuditAllowance allowance);

    /// <summary>
    /// The verdict the middleware stashed for this request.
    /// </summary>
    /// <returns>The allowance, or <see langword="null"/> when this route has no command capability gate.</returns>
    AuditAllowance? ReadAllowance(HttpContext context);
}
