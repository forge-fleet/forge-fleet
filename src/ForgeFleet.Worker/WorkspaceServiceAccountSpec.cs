namespace ForgeFleet.Worker;

/// <summary>
/// The namespace's <c>default</c> ServiceAccount, with token automount disabled. A namespace gets one
/// automatically with automount on, so setting it off is the control that keeps an attempt from receiving a
/// projected API token it has no permission to use (SPEC §17 SEC-02, ADR-0028).
/// </summary>
public sealed record WorkspaceServiceAccountSpec
{
    public string Name { get; init; } = "default";

    /// <summary>Always false. A value of true is the privilege the namespace templates exist to remove.</summary>
    public bool AutomountServiceAccountToken { get; init; }
}
