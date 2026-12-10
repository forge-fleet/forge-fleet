using Microsoft.Extensions.Configuration;

namespace ForgeFleet.Supervisor;

/// <summary>
/// The Supervisor's runtime selection and the settings a real adapter needs. The section is
/// <c>Supervisor:Runtime</c>, matching the shipped files, and the adapter is selected explicitly: an unknown value is a
/// startup refusal rather than a fallback to the fake, so a misconfigured host cannot claim the contract without a
/// real engine. SPEC §16.7.
/// </summary>
public sealed class SupervisorRuntimeOptions
{
    public const string SectionName = "Supervisor:Runtime";

    /// <summary>The deterministic adapter used when no adapter is configured. SPEC §16.7, ADR-0029.</summary>
    public const string FakeAdapter = "Fake";

    /// <summary>The Pi RPC adapter, the first real engine behind <c>IAgentRuntime</c>. SPEC §16.7, ADR-0041.</summary>
    public const string PiAdapter = "Pi";

    /// <summary>
    /// A name registered in <see cref="SupervisorRuntimeAdapterCatalog"/>. A missing value is
    /// <see cref="FakeAdapter"/>; anything else is refused by <see cref="Bind"/>.
    /// </summary>
    public string Adapter { get; set; } = FakeAdapter;

    /// <summary>
    /// The fallback working directory for a run whose <c>AgentTask.WorkspacePath</c> is absent. The adapter refuses a
    /// start when neither is present instead of inheriting the Supervisor's own directory. SPEC §16.7.
    /// </summary>
    public string? WorkspacePath { get; set; }

    /// <summary>The attempt-scoped Gateway endpoint written into <c>models.json</c>. Never an upstream provider URL.</summary>
    public string? GatewayBaseUrl { get; set; }

    /// <summary>The provider id declared in <c>models.json</c> and passed to <c>--provider</c>. Defaults to the image's id.</summary>
    public string Provider { get; set; } = "forge-fleet";

    /// <summary>The model id declared in <c>models.json</c> and passed to <c>--model</c>.</summary>
    public string? Model { get; set; }

    /// <summary>The Pi executable. A separate setting so a scripted Pi can prove the protocol without a model call.</summary>
    public string Executable { get; set; } = "pi";

    /// <summary>
    /// How this host reaches Pi. <see cref="TransportProcess"/> starts Pi as a child of the Supervisor, which is the
    /// in-container shape; <see cref="TransportBridge"/> connects to the bridge inside the agent container over the
    /// Pod's loopback. Unset means <see cref="TransportProcess"/>. ADR-0045.
    /// </summary>
    public string Transport { get; set; } = TransportProcess;

    /// <summary>Pi runs as a child of this process and speaks over its stdio pipes. SPEC §16.7.</summary>
    public const string TransportProcess = "Process";

    /// <summary>
    /// Pi runs in the agent container behind <c>forge-fleet-agent bridge</c>, which the Supervisor reaches over the
    /// Pod's loopback. A bridge that cannot be reached refuses the start. ADR-0045.
    /// </summary>
    public const string TransportBridge = "Bridge";

    /// <summary>
    /// The bridge's loopback base URL, for example <c>http://127.0.0.1:43124</c>. Used only by
    /// <see cref="TransportBridge"/>; a non-loopback URL or a default port is refused. ADR-0045.
    /// </summary>
    public string? BridgeEndpoint { get; set; }

    /// <summary>
    /// The directory Pi's configuration is written to in <see cref="TransportBridge"/> mode, as a path inside the agent
    /// container. It must be a volume both containers mount: the Supervisor writes <c>models.json</c> and the steer key
    /// here, and Pi reads them from the other container, whose filesystem namespace is otherwise separate. A relative
    /// path, or the Supervisor's own temp directory, is refused rather than handed across the bridge as a path Pi
    /// cannot open. ADR-0045.
    /// </summary>
    public string AgentDirectoryPath { get; set; } = "/var/run/forge-fleet/agent";

    /// <summary>
    /// The mount point of the shared attempt volume in the Supervisor container. The per-session directory is created
    /// beneath it, so the path this host writes to and the <see cref="AgentDirectoryPath"/> it sends in the frame are
    /// the same file under two mounts. Used only by <see cref="TransportBridge"/>. ADR-0045.
    /// </summary>
    public string SharedVolumePath { get; set; } = "/var/run/forge-fleet/agent";

    /// <summary>Whether a session reaches Pi over the bridge instead of starting it as a child.</summary>
    public bool UsesBridge =>
        string.Equals(Transport?.Trim(), TransportBridge, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The Pi extension channel. Immediate steering is advertised only for a session whose health check succeeds;
    /// when it is disabled or unreachable the adapter stays queue-only and refuses <c>Immediate</c> explicitly.
    /// SPEC §16.3, ADR-0043.
    /// </summary>
    public PiSteeringOptions Steering { get; set; } = new();

    /// <summary>How long the startup handshake and initial prompt may take before the start is refused.</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a steer sent through the extension channel may take before the adapter reports an indeterminate
    /// result. Kept separate from <see cref="CommandTimeout"/> because this request is not an RPC record on Pi's
    /// stdin and an acknowledgement may already have reached the session.
    /// </summary>
    public TimeSpan SteerTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long an abort or status request may take before the adapter reports an indeterminate result. Kept
    /// separate from <see cref="StartTimeout"/> because a slow start is a refusal, while a slow command may already
    /// have reached Pi. A queued steer uses this too; an immediate steer uses <see cref="SteerTimeout"/> because it
    /// is an HTTP acknowledgement rather than an RPC record.
    /// </summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a stopping session gets after stdin closes before its process tree is killed.</summary>
    public TimeSpan ShutdownGrace { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The largest single RPC record the adapter buffers. Pi truncates ordinary tool output, but image blocks and
    /// extension payloads are larger, so this is a memory guard rather than a protocol ceiling. A record over the
    /// bound is dropped and the reader resynchronizes at its LF; the session keeps running. SPEC §16.7.
    /// </summary>
    public int MaxRecordBytes { get; set; } = PiRpcJsonLineReader.DefaultMaxRecordBytes;

    /// <summary>
    /// Reads <see cref="SectionName"/> and normalizes the adapter name. An unknown adapter throws here, before the
    /// host starts, so the refusal is testable without launching the Supervisor and there is no fallback to the fake.
    /// </summary>
    public static SupervisorRuntimeOptions Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = configuration.GetSection(SectionName).Get<SupervisorRuntimeOptions>()
            ?? new SupervisorRuntimeOptions();

        options.Adapter = SupervisorRuntimeAdapterCatalog.Normalize(options.Adapter);

        // An unset transport is the in-container child, so an existing host keeps working unchanged. A value that is
        // neither name is refused here rather than silently treated as the child: a Supervisor that believes it is on
        // the bridge but started a child would be unreachable from the sidecar and would report on the wrong process.
        var transport = string.IsNullOrWhiteSpace(options.Transport) ? TransportProcess : options.Transport.Trim();
        if (!string.Equals(transport, TransportProcess, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(transport, TransportBridge, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Unknown Supervisor:Runtime:Transport '{options.Transport}'. Use '{TransportProcess}' or '{TransportBridge}'.");
        }

        options.Transport = string.Equals(transport, TransportBridge, StringComparison.OrdinalIgnoreCase)
            ? TransportBridge
            : TransportProcess;

        // The bridge hands a path to a process in another container. Both halves must be absolute, or the frame names a
        // directory Pi cannot resolve, so a relative value is refused here rather than at the first session. The
        // per-session directory keeps its 0700 mode under whichever mount the Supervisor sees. ADR-0045, LLM-01.
        if (options.UsesBridge)
        {
            RequireAbsolute(options.AgentDirectoryPath, nameof(AgentDirectoryPath));
            RequireAbsolute(options.SharedVolumePath, nameof(SharedVolumePath));
        }

        return options;
    }

    private static void RequireAbsolute(string? path, string name)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            throw new InvalidOperationException(
                $"Supervisor:Runtime:{name} must be an absolute path when Supervisor:Runtime:Transport is '{TransportBridge}'.");
        }
    }
}
