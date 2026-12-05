namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// One pull's answer, as the Worker holds it. An empty <see cref="Commands"/> is the ordinary "nothing
/// to deliver" case; <see cref="HasMore"/> asks for another poll at once instead of waiting. SPEC §16.4.
/// </summary>
public sealed record CommandBatch(IReadOnlyList<WorkerCommand> Commands, long NextSequence, bool HasMore)
{
    public static CommandBatch Empty(long nextSequence) => new([], nextSequence, HasMore: false);
}
