namespace ForgeFleet.Supervisor;

/// <summary>
/// The one extension-presence check shared by the channel and the process launcher. If the package is absent the
/// adapter must not write a key file, export the channel environment, or probe a loopback endpoint: a listener that
/// happens to answer would otherwise receive the attempt's key even though Pi loaded no extension. SPEC §16.3.
/// </summary>
internal static class PiExtensionPackage
{
    /// <summary>
    /// Whether the pinned package is present. Over the bridge it lives in the agent container, so it is checked at the
    /// path Pi will resolve rather than here: a missing package there makes Pi refuse the start, and checking the
    /// Supervisor's own filesystem would always be false and leave every bridged session silently queue-only.
    /// ADR-0045.
    /// </summary>
    public static bool Exists(SupervisorRuntimeOptions options) =>
        options is null || options.UsesBridge || Exists(options.Steering.ExtensionPath);

    private static bool Exists(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && (File.Exists(path)
            || (Directory.Exists(path) && File.Exists(Path.Combine(path, "package.json"))));
}
