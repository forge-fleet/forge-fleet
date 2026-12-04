namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// One pull's answer. An empty <see cref="Commands"/> is a normal answer, so a worker can long-poll
/// without treating "nothing yet" as an error. SPEC §16.4.
/// </summary>
/// <param name="Commands">The commands handed over, in sequence order.</param>
/// <param name="NextSequence">
/// The sequence to pass on the next pull. It is the highest sequence handed over, or the request's
/// cursor unchanged when the batch was empty.
/// </param>
/// <param name="HasMore">Whether more deliverable commands remain beyond this batch.</param>
public sealed record CommandBatch(IReadOnlyList<PulledCommand> Commands, long NextSequence, bool HasMore);
