using System.Diagnostics;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// Chooses how a session reaches Pi. In-container mode starts Pi as this process's child and speaks to its pipes; the
/// sidecar mode connects to the bridge inside the agent container, which starts Pi and relays the same records. The
/// choice is configuration, and a bridge that cannot be reached refuses the start rather than falling back to a child
/// that is not there. SPEC §16.7, ADR-0045.
/// </summary>
internal sealed class PiTransportFactory(SupervisorRuntimeOptions options)
{
    public async Task<PiTransport> StartAsync(
        string workspace,
        string agentDirectory,
        string providerId,
        string model,
        PiSteerLaunch? steering,
        CancellationToken cancellationToken)
    {
        if (options.UsesBridge)
        {
            return await PiBridgeTransport.StartAsync(
                options,
                workspace,
                agentDirectory,
                providerId,
                model,
                steering,
                cancellationToken).ConfigureAwait(false);
        }

        return new PiProcessTransport(StartProcess(workspace, agentDirectory, providerId, model, steering));
    }

    private Process StartProcess(
        string workspace,
        string agentDirectory,
        string providerId,
        string model,
        PiSteerLaunch? steering)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = PiLaunch.Executable(options),
            WorkingDirectory = workspace,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in PiLaunch.Arguments(options, providerId, model, steering))
        {
            startInfo.ArgumentList.Add(argument);
        }

        // An inherited environment is not a credential boundary: only the base allowlist plus the session's own
        // non-credential values cross into Pi. SPEC §16.7, LLM-01.
        var inherited = new HashSet<string>(
            PiEnvironment.Allowlist,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var name in startInfo.Environment.Keys.Where(name => !inherited.Contains(name)).ToArray())
        {
            startInfo.Environment.Remove(name);
        }

        foreach (var (name, value) in PiLaunch.ExtraEnvironment(options, agentDirectory, steering))
        {
            startInfo.Environment[name] = value;
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
            {
                throw new PiRpcStartException(
                    RuntimeErrorCodes.AdapterUnavailable,
                    "The Pi process could not be started.");
            }
        }
        catch
        {
            process.Dispose();
            throw;
        }

        return process;
    }
}
