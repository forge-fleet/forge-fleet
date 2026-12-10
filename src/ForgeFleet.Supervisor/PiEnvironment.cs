namespace ForgeFleet.Supervisor;

/// <summary>
/// The variables Pi may inherit from this process. The bridge applies the same shape to its own environment before it
/// spawns Pi, so neither container hands Pi a credential it did not ask for. SPEC §16.7, LLM-01.
/// </summary>
internal static class PiEnvironment
{
    public static readonly string[] Allowlist =
    [
        "PATH", "HOME", "TMPDIR", "TMP", "TEMP", "LANG", "LC_ALL", "TERM",
        "SystemRoot", "WINDIR", "ComSpec", "PATHEXT", "USERPROFILE", "HOMEDRIVE", "HOMEPATH",
    ];
}
