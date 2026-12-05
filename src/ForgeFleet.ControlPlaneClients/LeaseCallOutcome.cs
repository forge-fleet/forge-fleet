namespace ForgeFleet.ControlPlaneClients;

/// <summary>What the Control Plane said about a heartbeat or a release. SPEC §11.3.</summary>
public enum LeaseCallOutcome
{
    Accepted,

    /// <summary>A later holder superseded this lease, so the worker has lost the run.</summary>
    Fenced,

    /// <summary>The call failed for a transient reason; the lease may still be held.</summary>
    Unavailable,
}
