namespace ForgeFleet.Supervisor;

/// <summary>
/// The Pi extension steering channel. It is opt-in because a host without the pinned extension must keep the
/// queue-only contract rather than probing an arbitrary endpoint. The endpoint is loopback-only: the key is an
/// attempt credential, and it must not cross a network boundary. SPEC §16.3, §16.7, ADR-0043.
/// </summary>
public sealed class PiSteeringOptions
{
    /// <summary>
    /// Whether to load the extension and expose immediate steering when its health check succeeds. A false value
    /// leaves the adapter queue-only even when a session's task carries a steer key.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The extension channel's loopback base URL, for example <c>http://127.0.0.1:43123</c>. The adapter appends
    /// <c>/healthz</c> and <c>/steer</c>. A non-loopback or default-port URL is refused before launch.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>
    /// The pinned Pi package loaded with <c>-e</c>. The image installs it at this path; a host that does not have
    /// the extension leaves <see cref="Enabled"/> false. A missing path makes the health check fail, not the run.
    /// </summary>
    public string ExtensionPath { get; set; } = "/opt/forge-fleet/pi/extensions/forge-fleet-steer";

    /// <summary>The header carrying the attempt-scoped steer key. The extension rejects a missing or wrong value.</summary>
    public string KeyHeader { get; set; } = "X-ForgeFleet-Steer-Key";

    /// <summary>
    /// How long the startup health check may take. This is separate from <c>SteerTimeout</c>: a slow probe only
    /// decides whether immediate steering is advertised for this session; it never fails the start.
    /// </summary>
    public TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(2);
}
