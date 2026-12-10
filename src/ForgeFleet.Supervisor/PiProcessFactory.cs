using System.Diagnostics;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// Starts the Pi child with the protocol arguments and a deliberately small environment. An inherited environment is
/// not a credential boundary: only non-credential variables a child needs cross into the process, plus the
/// token-bearing agent directory. The attempt credential itself travels in <c>models.json</c>, not the environment.
/// SPEC §16.7, LLM-01.
/// </summary>
internal sealed class PiProcessFactory(SupervisorRuntimeOptions options)
{
    private static readonly string[] InheritedEnvironmentVariables =
    [
        "PATH", "HOME", "TMPDIR", "TMP", "TEMP", "LANG", "LC_ALL", "TERM",
        "SystemRoot", "WINDIR", "ComSpec", "PATHEXT", "USERPROFILE", "HOMEDRIVE", "HOMEPATH",
    ];

    public Process Start(string workspace, string agentDirectory, string providerId, string model)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(options.Executable) ? "pi" : options.Executable,
            WorkingDirectory = workspace,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        startInfo.ArgumentList.Add("--mode");
        startInfo.ArgumentList.Add("rpc");
        startInfo.ArgumentList.Add("--no-session");
        startInfo.ArgumentList.Add("-na");
        startInfo.ArgumentList.Add("--provider");
        startInfo.ArgumentList.Add(providerId);
        startInfo.ArgumentList.Add("--model");
        startInfo.ArgumentList.Add(model);

        var inherited = new HashSet<string>(
            InheritedEnvironmentVariables,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var name in startInfo.Environment.Keys.Where(name => !inherited.Contains(name)).ToArray())
        {
            startInfo.Environment.Remove(name);
        }

        startInfo.Environment["PI_CODING_AGENT_DIR"] = agentDirectory;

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
