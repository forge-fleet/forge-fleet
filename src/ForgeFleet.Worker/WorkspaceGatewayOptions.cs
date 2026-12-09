namespace ForgeFleet.Worker;

/// <summary>
/// The LLM Gateway a workspace may reach directly, so Copilot CLI can make a model call at all
/// (SPEC §6.2, §15, §17 SEC-03). The namespace and port are operator configuration, never a hostname
/// baked into the template: the rendered NetworkPolicy selects the namespace the Gateway actually runs
/// in, and a deployment that moves it changes configuration rather than code.
/// </summary>
public sealed class WorkspaceGatewayOptions
{
    /// <summary>
    /// The namespace the Gateway runs in. Required when workspace provisioning is enabled. An unset value
    /// must stop the Worker rather than silently omit the peer: a workspace that cannot reach the Gateway
    /// fails at its first model request, and an allow rule for a default namespace nobody chose would widen
    /// the policy beyond what the operator configured. SPEC §6.2, §17 SEC-03.
    /// </summary>
    public string Namespace { get; set; } = string.Empty;

    /// <summary>The Gateway's TCP port, the one its Service exposes to attempt namespaces.</summary>
    public int Port { get; set; } = 8080;
}
