namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// Handle to a running session. <paramref name="SessionId"/> is opaque to the platform.
/// </summary>
public sealed record RuntimeSession(string SessionId, RuntimeCapabilities Capabilities);
