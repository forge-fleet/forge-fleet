using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// Resolves and validates the values a Pi session is allowed to launch with. Every refusal happens before a child
/// process exists, so a bad task or host setting cannot leave a process or credential-bearing directory behind.
/// SPEC §16.3, §16.7, LLM-01.
/// </summary>
internal sealed class PiSessionConfiguration(SupervisorRuntimeOptions options)
{
    public string ProviderId =>
        string.IsNullOrWhiteSpace(options.Provider) ? "forge-fleet" : options.Provider;

    public string GatewayBaseUrl => options.GatewayBaseUrl!;

    public string Model => options.Model!;

    public string ResolveWorkspace(AgentTask task)
    {
        var workspace = string.IsNullOrWhiteSpace(task.WorkspacePath)
            ? options.WorkspacePath
            : task.WorkspacePath;

        if (string.IsNullOrWhiteSpace(workspace))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "No workspace is configured for the run; Pi is never started in the Supervisor's own directory.");
        }

        var fullPath = Path.GetFullPath(workspace);
        if (!Directory.Exists(fullPath))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                $"The Pi workspace '{fullPath}' does not exist.");
        }

        return fullPath;
    }

    public static string RequireAttemptToken(AgentTask task)
    {
        if (string.IsNullOrWhiteSpace(task.AttemptToken))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "The run has no attempt-scoped credential; Pi is not started without one.");
        }

        return task.AttemptToken;
    }

    public void RequireGatewaySettings()
    {
        if (string.IsNullOrWhiteSpace(options.GatewayBaseUrl)
            || !Uri.TryCreate(options.GatewayBaseUrl, UriKind.Absolute, out var gateway)
            || (gateway.Scheme != Uri.UriSchemeHttp && gateway.Scheme != Uri.UriSchemeHttps))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "Supervisor:Runtime:GatewayBaseUrl must be an absolute http(s) URL.");
        }

        if (string.IsNullOrWhiteSpace(options.Model))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "Supervisor:Runtime:Model is required; the Gateway does not expose a model catalogue.");
        }
    }
}
