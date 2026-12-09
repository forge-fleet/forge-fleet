namespace ForgeFleet.Contracts.Events;

/// <summary>
/// The <c>scope</c> values a <see cref="AgentEventNames.CredentialRevoked"/> payload may carry. Two of them
/// are <see cref="ForgeFleet.Contracts.Llm.GrantScope"/> names, because the LLM credential is what that enum
/// scopes; the third names the GitHub installation token, which the Gateway knows nothing about.
/// </summary>
/// <remarks>
/// The values live in code so a writer cannot invent a fourth meaning at a payload site — a consumer that
/// switches on the value then has a closed set to switch over. A scope of <see langword="null"/> in a payload
/// still means "every credential for the attempt", which is the LLM revoke's own convention. ADR-0023,
/// ADR-0039.
/// </remarks>
public static class CredentialRevocationScopes
{
    /// <summary>The run's GitHub App installation token. Not an LLM scope; it is a separate credential. ADR-0039.</summary>
    public const string GitHub = "GitHub";
}
