namespace ForgeFleet.Worker;

/// <summary>What the Control Plane said when the Worker tried to register. SPEC §19, ADR-0025.</summary>
public enum WorkerRegistrationOutcome
{
    /// <summary>The worker is registered and may claim work.</summary>
    Registered,

    /// <summary>The call failed or was refused; the Worker must not start taking work.</summary>
    Refused,
}
