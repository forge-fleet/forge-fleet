namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// The body of a pull. <see cref="NextSequence"/> is the cursor to send next, and
/// <see cref="HasMore"/> tells a worker to poll again at once rather than wait. An empty
/// <see cref="Commands"/> with <see cref="HasMore"/> false is the ordinary "nothing to deliver" answer.
/// SPEC §16.4.
/// </summary>
public sealed record CommandBatchResponse(
    string RunId,
    long NextSequence,
    bool HasMore,
    IReadOnlyList<CommandDeliveryResponse> Commands);
