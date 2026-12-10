namespace ForgeFleet.Supervisor;

/// <summary>
/// The one extension-presence check shared by the channel and the process launcher. If the package is absent the
/// adapter must not write a key file, export the channel environment, or probe a loopback endpoint: a listener that
/// happens to answer would otherwise receive the attempt's key even though Pi loaded no extension. SPEC §16.3.
/// </summary>
internal static class PiExtensionPackage
{
    public static bool Exists(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && (File.Exists(path)
            || (Directory.Exists(path) && File.Exists(Path.Combine(path, "package.json"))));
}
