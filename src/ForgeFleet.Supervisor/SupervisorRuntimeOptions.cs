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
    /// <c>Fake</c> or <c>Pi</c>. A missing value is <see cref="FakeAdapter"/>; anything else is refused by
    /// <see cref="Bind"/>.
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

    /// <summary>How long a command or the startup handshake may take before the adapter reports unavailability.</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a stopping session gets after stdin closes before its process tree is killed.</summary>
    public TimeSpan ShutdownGrace { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Reads <see cref="SectionName"/> and normalizes the adapter name. An unknown adapter throws here, before the
    /// host starts, so the refusal is testable without launching the Supervisor and there is no fallback to the fake.
    /// </summary>
    public static SupervisorRuntimeOptions Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = configuration.GetSection(SectionName).Get<SupervisorRuntimeOptions>()
            ?? new SupervisorRuntimeOptions();

        options.Adapter = NormalizeAdapter(options.Adapter);
        return options;
    }

    private static string NormalizeAdapter(string? adapter)
    {
        if (string.IsNullOrWhiteSpace(adapter))
        {
            return FakeAdapter;
        }

        if (string.Equals(adapter, FakeAdapter, StringComparison.OrdinalIgnoreCase))
        {
            return FakeAdapter;
        }

        // "PiRpc" is the class name and a natural spelling in configuration; both name the same adapter.
        if (string.Equals(adapter, PiAdapter, StringComparison.OrdinalIgnoreCase)
            || string.Equals(adapter, "PiRpc", StringComparison.OrdinalIgnoreCase))
        {
            return PiAdapter;
        }

        throw new InvalidOperationException(
            $"Unknown Supervisor:Runtime:Adapter '{adapter}'. Use '{FakeAdapter}' or '{PiAdapter}'.");
    }
}
