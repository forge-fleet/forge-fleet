namespace ForgeFleet.ControlPlane;

/// <summary>A required lifecycle credential operation failed before a command could be handed over.</summary>
public sealed class LifecycleGatewayUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);
