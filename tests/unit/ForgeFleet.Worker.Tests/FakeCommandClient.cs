namespace ForgeFleet.Worker.Tests;

/// <summary>
/// A scripted command surface. Each pull returns the next queued answer, so a test states exactly what
/// the Control Plane hands over; the client records the cursor each pull carried and the commands each
/// acknowledgement named, which is how the loop's at-least-once behaviour is asserted. SPEC §16.4.
/// </summary>
public sealed class FakeCommandClient : ICommandClient
{
    private readonly Queue<CommandPullOutcome> _pulls = new();

    public List<long> PullCursors { get; } = [];

    public List<(string CommandId, CommandReport Report)> Acknowledgements { get; } = [];

    public CommandAcknowledgementOutcome AcknowledgementOutcome { get; set; } = CommandAcknowledgementOutcome.Accepted;

    public int PullCount => PullCursors.Count;

    public void Enqueue(params CommandPullOutcome[] pulls)
    {
        foreach (var pull in pulls)
        {
            _pulls.Enqueue(pull);
        }
    }

    public Task<CommandPullOutcome> PullAsync(
        WorkerLease lease,
        long afterSequence,
        CancellationToken cancellationToken)
    {
        PullCursors.Add(afterSequence);

        // Once the scripted answers run out, keep reporting nothing to deliver so an exhausted script is
        // never mistaken for a batch the loop still owes an acknowledgement.
        var answer = _pulls.Count > 0
            ? _pulls.Dequeue()
            : new CommandPullOutcome.Pulled(CommandBatch.Empty(afterSequence));

        return Task.FromResult(answer);
    }

    public Task<CommandAcknowledgementOutcome> AcknowledgeAsync(
        WorkerLease lease,
        string commandId,
        CommandReport report,
        CancellationToken cancellationToken)
    {
        Acknowledgements.Add((commandId, report));
        return Task.FromResult(AcknowledgementOutcome);
    }
}
