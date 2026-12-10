namespace ForgeFleet.Supervisor.Tests;

/// <summary>The adapter's existing protocol tests over Pi as a child of this process. SPEC §16.7.</summary>
public sealed class PiRpcAgentRuntimeProcessTests : PiRpcAgentRuntimeTests
{
}

/// <summary>
/// The same assertions, unchanged, with the session reaching Pi through the real agent-side bridge on loopback. This is
/// the transport the sidecar Pod uses, so the framing, handshake, steering refusal, malformed-record, and process-tree
/// guarantees are re-run rather than restated. SPEC §16.7, ADR-0045.
/// </summary>
public sealed class PiRpcAgentRuntimeBridgeTests(BridgeFixture bridge) : PiRpcAgentRuntimeTests, IClassFixture<BridgeFixture>
{
    protected override void ConfigureTransport(SupervisorRuntimeOptions options)
    {
        options.Transport = SupervisorRuntimeOptions.TransportBridge;
        options.BridgeEndpoint = bridge.Bridge!.Endpoint;
    }
}
