namespace ForgeFleet.LlmGateway.Persistence;

/// <summary>
/// One issued credential for an attempt grant. An attempt has an ordinary credential and, once it
/// transitions to finalizing, a finalization credential; both point at the same
/// <see cref="GrantRecord"/>, so their spend lands in one ledger and neither can believe it has
/// headroom the other already spent. The scope lives on the credential, not the grant, because it
/// qualifies the token rather than the budget. SPEC §15.2, ADR-0018.
/// </summary>
/// <remarks>
/// <para>
/// This is why the token hash is not the grant's key. An agent legitimately holds the ordinary
/// token, so that token must not be the thing that unlocks the finalization reserve; a second hash
/// with a finalizing scope is. Keeping them as two credentials over one row is also what makes
/// "no budget beyond the overall hard limit" structural: there is only one set of counters to
/// exceed, and both credentials reserve from it.
/// </para>
/// <para>
/// The request counter is per credential, while the budget counters are per grant. An attempt that
/// has spent its whole ordinary request cap must still be able to finalize, so the finalization
/// credential carries its own allowance and its own count; the grant row's
/// <see cref="GrantRecord.RequestLimit"/> widens to <em>ordinary + finalization</em> so the
/// attempt-wide total stays the ceiling. SPEC §15.2, ADR-0019.
/// </para>
/// </remarks>
public sealed class GrantCredentialRecord
{
    /// <summary>SHA-256 of the token in lowercase hex. The raw token is never stored. SPEC LLM-01.</summary>
    public required string TokenHash { get; set; }

    /// <summary>Owning grant, and therefore the attempt whose budget this credential spends.</summary>
    public required string TokenHashOfGrant { get; set; }

    /// <summary>
    /// <see cref="ForgeFleet.Contracts.Llm.GrantScope"/> as a string, the same way usage status is
    /// stored: names are readable in a dump and do not change meaning if an enum member moves.
    /// </summary>
    public required string Scope { get; set; }

    /// <summary>
    /// This credential's own request allowance. An ordinary credential carries the attempt's
    /// original limit; a finalization credential carries the allowance the operator asked for, and
    /// the grant row's <see cref="GrantRecord.RequestLimit"/> widens to the sum so the attempt-wide
    /// total is the ceiling. SPEC §15.2, ADR-0019.
    /// </summary>
    public int RequestLimit { get; set; }

    /// <summary>
    /// Requests made through this credential. Per-credential counting is what lets a finalization
    /// credential spend its own allowance after ordinary work has exhausted the ordinary one, while
    /// the grant row's <see cref="GrantRecord.RequestsUsed"/> keeps the attempt-wide total that
    /// neither credential may exceed. SPEC §15.2, ADR-0019.
    /// </summary>
    public int RequestsUsed { get; set; }

    /// <summary>
    /// Mirrors <see cref="GrantRecord.RevokedAt"/>. Revocation is recorded once on the grant row, so
    /// one attempt cannot end up with one credential revoked and another not; the column exists here
    /// only so the revoke scan can select credentials without joining every grant row. SPEC LLM-04.
    /// </summary>
    public DateTimeOffset? RevokedAt { get; set; }
}
