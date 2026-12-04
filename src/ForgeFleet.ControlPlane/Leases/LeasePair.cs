namespace ForgeFleet.ControlPlane.Leases;

/// <summary>A lapsed lease's identity and run, captured before any row is locked.</summary>
internal sealed record LeasePair(string LeaseId, string RunId);
