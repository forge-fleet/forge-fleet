namespace ForgeFleet.Contracts.Llm;

/// <summary>
/// What a credential is allowed to spend. An attempt has two credentials over one ledger: the
/// ordinary token, which cannot touch the finalization reserve, and the finalization token, which
/// can. They are distinct credentials because an ordinary token lives in the untrusted workspace,
/// so it must not be the key to the budget kept back for finalization. SPEC §15.2.
/// </summary>
public enum GrantScope
{
    /// <summary>Ordinary model work. Cannot reserve against the finalization reserve. SPEC §15.2.</summary>
    Ordinary,

    /// <summary>
    /// Finalization work. May reserve against the finalization reserve, still bounded by the same
    /// overall hard limits. SPEC §15.2.
    /// </summary>
    Finalization,
}
