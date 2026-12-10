namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// How the Worker finds and authenticates to the Control Plane, and how often it polls and renews.
/// SPEC §6.2 path 3, §19.1.
/// </summary>
/// <remarks>
/// The worker authenticates with a bearer token that the Control Plane accepts as the worker's
/// identity (Development: a <c>dotnet user-jwts</c> token whose subject is <see cref="WorkerId"/>).
/// This is not a production worker identity: the outbound mutual-TLS control channel of SPEC §6.2
/// path 3 and worker attestation are not implemented, so the token is only as strong as the
/// Development scheme that issues it. Registration records what a token-bearing caller says about
/// itself; it does not prove it (ADR-0003, ADR-0021, ADR-0025).
/// </remarks>
public sealed class WorkerControlPlaneOptions
{
    public const string SectionName = "Worker:ControlPlane";

    /// <summary>Base URL of the Control Plane, for example <c>http://localhost:5031</c>. Required.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The worker's identity. It must equal the bearer token's subject, or every call is 403.</summary>
    public string WorkerId { get; set; } = "worker-local";

    /// <summary>Bearer token presented to the Control Plane. Development only; see the remarks. Never logged.</summary>
    public string? Token { get; set; }

    /// <summary>
    /// A file whose contents are the bearer token, read once at startup and assigned to <see cref="Token"/>. A mounted
    /// Kubernetes Secret projected as a file is the supported way to hand the Supervisor its credential: unlike an
    /// environment variable, it is not visible in <c>/proc/&lt;pid&gt;/environ</c>, cannot be inherited by a child, and
    /// appears in no <c>docker inspect</c> output. Left unset, <see cref="Token"/> is used as given. SPEC §17 SEC-06.
    /// </summary>
    public string? TokenFile { get; set; }

    /// <summary>How often to ask for work when the queue is empty.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How often to renew a held lease, and also how often to heartbeat the registration. Must be
    /// shorter than the Control Plane's lease duration and its worker heartbeat timeout.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// What this Worker advertises it can offer, for example <c>kubernetes</c>. It is the Worker's
    /// capability, not the agent runtime's (SPEC §16.7); the Control Plane records it and refuses no
    /// work on it yet (ADR-0025).
    /// </summary>
    public IReadOnlyList<string> Capabilities { get; set; } = [];
}
