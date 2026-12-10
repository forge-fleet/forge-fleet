namespace ForgeFleet.Supervisor;

/// <summary>
/// The variables Pi may inherit when it is a child of this process. This list is not the bridge's; the bridge has its
/// own <c>BASE_ENVIRONMENT</c> in `images/agent-pi/agent/start-frame.mjs`, and the two differ on purpose: a Linux
/// container needs <c>USER</c>/<c>LOGNAME</c>/<c>SHELL</c>, while this host may run on Windows and needs its own names.
/// Neither is generated from the other; both are the same policy — no name that holds a credential — applied to two
/// different operating environments. SPEC §16.7, LLM-01.
/// </summary>
internal static class PiEnvironment
{
    public static readonly string[] Allowlist =
    [
        "PATH", "HOME", "TMPDIR", "TMP", "TEMP", "LANG", "LC_ALL", "TERM",
        "SystemRoot", "WINDIR", "ComSpec", "PATHEXT", "USERPROFILE", "HOMEDRIVE", "HOMEPATH",
    ];
}
