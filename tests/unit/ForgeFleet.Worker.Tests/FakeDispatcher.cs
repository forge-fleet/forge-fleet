using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// A scripted runtime hand-over. Records every command the loop offered it and answers with the application the test
/// configured, so the loop's report is proven to come from the adapter's answer rather than from a constant.
/// SPEC §12.3, §16.3.
/// </summary>
public sealed class FakeDispatcher : IAgentCommandDispatcher
{
    private readonly Queue<CommandApplication> _answers = new();

    public List<RuntimeCommand> Dispatched { get; } = [];

    public void Enqueue(params CommandApplication[] answers)
    {
        foreach (var answer in answers)
        {
            _answers.Enqueue(answer);
        }
    }

    public Task<CommandApplication> DispatchAsync(RuntimeCommand command, CancellationToken cancellationToken)
    {
        Dispatched.Add(command);

        var answer = _answers.Count > 0
            ? _answers.Dequeue()
            : CommandApplication.Applied();

        return Task.FromResult(answer);
    }
}
