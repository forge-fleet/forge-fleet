using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// A scripted registration surface. It records the order the loop registers, beats, releases, and
/// deregisters in, which is what the register-before-claim and drain-then-deregister rules are
/// asserted against. SPEC §19, ADR-0025.
/// </summary>
public sealed class FakeWorkerClient : IWorkerClient
{
    public List<WorkerState> Registered { get; } = [];

    /// <summary>The state a successful registration reports; also the outcome's default Ready.</summary>
    public WorkerState RegistrationState { get; set; } = WorkerState.Ready;

    public WorkerRegistrationOutcome Outcome { get; set; } = WorkerRegistrationOutcome.Registered;

    /// <summary>The state each heartbeat reports; <see langword="null"/> models an unconfirmed beat.</summary>
    public Queue<WorkerState?> Heartbeats { get; } = new();

    public WorkerState HeartbeatDefault { get; set; } = WorkerState.Ready;

    public int DeregisterCount { get; private set; }

    /// <summary>
    /// Every registration call the loop made, in order. A lease fake can append to the same list, so one
    /// assertion can prove "registered before the first claim" rather than two separate facts.
    /// </summary>
    public List<string> Sequence { get; } = [];

    public Task<RegistrationResult> RegisterAsync(WorkerState state, CancellationToken cancellationToken)
    {
        Registered.Add(state);
        Sequence.Add($"register:{state}");

        // A successful registration reports the state the platform assigns. Once an Unready row exists
        // the platform keeps it, so a registration that would have cleared it still answers Unready,
        // and a test can pin that even asking again does not help. ADR-0025.
        var assigned = Outcome is WorkerRegistrationOutcome.Registered && Unready
            ? WorkerState.Unready
            : (Outcome is WorkerRegistrationOutcome.Registered ? RegistrationState : WorkerState.Unready);

        return Task.FromResult(new RegistrationResult(Outcome, assigned));
    }

    /// <summary>Models a stored platform verdict: a refresh is accepted but cannot clear it.</summary>
    public bool Unready { get; set; }

    public Task<WorkerState?> HeartbeatAsync(CancellationToken cancellationToken)
    {
        Sequence.Add("heartbeat");
        var answer = Heartbeats.Count > 0 ? Heartbeats.Dequeue() : HeartbeatDefault;
        return Task.FromResult(answer);
    }

    public Task<bool> DeregisterAsync(CancellationToken cancellationToken)
    {
        DeregisterCount++;
        Sequence.Add("deregister");
        return Task.FromResult(true);
    }
}
