using System.Diagnostics;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// Starts the Pi child with the protocol arguments and a deliberately small environment. An inherited environment is
/// not a credential boundary: only non-credential variables a child needs cross into the process, plus the
/// token-bearing agent directory. The attempt credential itself travels in <c>models.json</c>, not the environment;
/// the extension channel receives a non-secret port, key-file path, and header name, and reads the key from that
/// 0600 file. SPEC §16.7, LLM-01, ADR-0043.
/// </summary>
internal sealed class PiProcessFactory(SupervisorRuntimeOptions options)
{
    private static readonly string[] InheritedEnvironmentVariables =
    [
        "PATH", "HOME", "TMPDIR", "TMP", "TEMP", "LANG", "LC_ALL", "TERM",
        "SystemRoot", "WINDIR", "ComSpec", "PATHEXT", "USERPROFILE", "HOMEDRIVE", "HOMEPATH",
    ];

    public Process Start(
        string workspace,
        string agentDirectory,
        string providerId,
        string model,
        PiSteerLaunch? steering = null)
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

        if (steering is not null && PiExtensionPackage.Exists(options.Steering.ExtensionPath))
        {
            // The pinned extension is loaded explicitly rather than through a project .pi directory. --no-approve
            // still refuses project resources, and the package path is root-owned in the image so the agent cannot
            // replace the code that handles its steering key. A missing package is not passed to Pi: Pi refuses a
            // non-existent -e path, and a misconfigured channel must leave the run queue-only rather than fail it.
            // ADR-0043.
            startInfo.ArgumentList.Add("-e");
            startInfo.ArgumentList.Add(options.Steering.ExtensionPath);
        }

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
        if (steering is not null)
        {
            startInfo.Environment["FORGEFLEET_STEER_PORT"] = steering.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            startInfo.Environment["FORGEFLEET_STEER_KEY_FILE"] = steering.KeyFile;
            // The header name is not a secret, and the extension must read the same one the adapter sends. Keeping
            // it in the environment means the setting has one source rather than a hardcoded copy in the package.
            startInfo.Environment["FORGEFLEET_STEER_KEY_HEADER"] = options.Steering.KeyHeader;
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
