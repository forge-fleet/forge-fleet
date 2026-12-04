namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// The stable codes the delivery surface puts in a problem response's <c>reason</c> extension, so a
/// worker branches on a value it can pin instead of prose. SPEC §12.3.
/// </summary>
public enum CommandDeliveryErrorCode
{
    /// <summary>The lease fence refused the call; the extension's <c>fence</c> field names which. SPEC §11.3.</summary>
    LeaseRefused,

    /// <summary>No command with that id exists on the run. SPEC §12.3.</summary>
    CommandNotFound,

    /// <summary>No run with that id exists. SPEC §12.3.</summary>
    RunNotFound,

    /// <summary>This grant never received the command, so it cannot acknowledge it. SPEC §16.4.</summary>
    CommandNotDelivered,

    /// <summary>
    /// The delivery table does not allow the requested transition; the extension's <c>deliveryStatus</c>
    /// field names where the command stands. SPEC §16.4.
    /// </summary>
    DeliveryStatusNotAllowed,
}
