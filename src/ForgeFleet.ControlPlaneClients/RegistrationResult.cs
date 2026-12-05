using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// The answer to a registration: whether it was accepted, and the state the platform now assigns.
/// These are two facts, not one: a registration may be accepted while the stored state stays
/// <see cref="WorkerState.Unready"/>, because that verdict is the platform's and a worker's own
/// registration does not clear it. The Worker must then not claim even though the call succeeded.
/// ADR-0025.
/// </summary>
public sealed record RegistrationResult(WorkerRegistrationOutcome Outcome, WorkerState State)
{
    public static RegistrationResult Refused { get; } =
        new(WorkerRegistrationOutcome.Refused, WorkerState.Unready);

    /// <summary>Whether the call succeeded and the platform now reports the worker ready.</summary>
    public bool CanClaim => Outcome is WorkerRegistrationOutcome.Registered && State is WorkerState.Ready;
}
