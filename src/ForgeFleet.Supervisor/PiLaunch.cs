namespace ForgeFleet.Supervisor;

/// <summary>
/// The argument vector and the environment additions a Pi session starts with, in one place because both transports use
/// them: the child-process transport passes them to <see cref="System.Diagnostics.ProcessStartInfo"/>, and the bridge
/// transport sends them in its start frame. Two copies would let the two transports launch different Pi commands while
/// appearing to share an adapter. SPEC §16.7.
/// </summary>
internal static class PiLaunch
{
    public static List<string> Arguments(
        SupervisorRuntimeOptions options,
        string providerId,
        string model,
        PiSteerLaunch? steering)
    {
        // --no-approve is the adapter's launch decision, not the container's: a cloned repository may ship
        // `.pi/extensions`, and RPC mode cannot show a trust prompt. It is passed here, on both transports, so the
        // sidecar shape does not depend on the agent entrypoint having been the process that started Pi.
        // SPEC §17, issue #95.
        List<string> arguments = ["--mode", "rpc", "--no-session", "-na", "--no-approve"];

        if (steering is not null && PiExtensionPackage.Exists(options.Steering.ExtensionPath))
        {
            // The pinned extension is loaded explicitly rather than through a project .pi directory. --no-approve
            // still refuses project resources, and the package path is root-owned in the image so the agent cannot
            // replace the code that handles its steering key. A missing package is not passed to Pi: Pi refuses a
            // non-existent -e path, and a misconfigured channel must leave the run queue-only rather than fail it.
            // ADR-0043.
            arguments.Add("-e");
            arguments.Add(options.Steering.ExtensionPath);
        }

        arguments.Add("--provider");
        arguments.Add(providerId);
        arguments.Add("--model");
        arguments.Add(model);
        return arguments;
    }

    /// <summary>
    /// The non-credential variables a session adds to Pi's environment: the token-bearing agent directory and the
    /// extension channel's port, key-file path, and header name. The attempt token itself stays in <c>models.json</c>.
    /// SPEC §16.3, LLM-01, ADR-0043.
    /// </summary>
    public static Dictionary<string, string> ExtraEnvironment(
        SupervisorRuntimeOptions options,
        string agentDirectory,
        PiSteerLaunch? steering)
    {
        return ExtraEnvironmentCore(options, agentDirectory, steering?.Port, steering?.KeyFile);
    }

    private static Dictionary<string, string> ExtraEnvironmentCore(
        SupervisorRuntimeOptions options,
        string agentDirectory,
        int? steerPort,
        string? steerKeyFile)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PI_CODING_AGENT_DIR"] = agentDirectory,
        };

        if (steerPort is not null && steerKeyFile is not null)
        {
            environment["FORGEFLEET_STEER_PORT"] =
                steerPort.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            environment["FORGEFLEET_STEER_KEY_FILE"] = steerKeyFile;
            // The header name is not a secret, and the extension must read the same one the adapter sends. Keeping
            // it in the environment means the setting has one source rather than a hardcoded copy in the package.
            environment["FORGEFLEET_STEER_KEY_HEADER"] = options.Steering.KeyHeader;
        }

        return environment;
    }

    public static string Executable(SupervisorRuntimeOptions options) =>
        string.IsNullOrWhiteSpace(options.Executable) ? "pi" : options.Executable;
}
