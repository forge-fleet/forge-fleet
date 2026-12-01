namespace ForgeFleet.Integrations;

/// <summary>
/// A GitHub call failed or was refused. Distinguishes a refusal of policy from a transport or
/// authentication failure, and never carries a credential in its message. SPEC §18.1.
/// </summary>
public sealed class GitHubIntegrationException : Exception
{
    public GitHubIntegrationException(string message) : base(message)
    {
    }

    public GitHubIntegrationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
