using k8s.Models;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// A cluster seam that records what the reconciler applied and can be told to refuse, to fail, or to let a test
/// observe a mutation. It stands in for the Kubernetes client so create/converge/delete decisions are asserted
/// in CI without a cluster; a real K3s run is a separate, opt-in check (issue #33).
/// </summary>
public sealed class FakeWorkspaceCluster : IWorkspaceCluster
{
    public List<WorkspaceDesiredState> Applied { get; } = [];

    public List<string> Deleted { get; } = [];

    /// <summary>The authority refusal a startup probe reports, or null when every permission is present.</summary>
    public string? AuthorityRefusal { get; set; }

    /// <summary>Thrown by the next <see cref="ApplyAsync"/>, to model RBAC denial or a transient failure.</summary>
    public Exception? ApplyThrows { get; set; }

    /// <summary>Thrown by the next <see cref="DeleteAsync"/>.</summary>
    public Exception? DeleteThrows { get; set; }

    /// <summary>Run after a successful apply, so a test can fence the worker between the apply and the record.</summary>
    public Func<Task>? AfterApply { get; set; }

    /// <summary>
    /// Number of <see cref="ApplyAsync"/> calls to run before checking the fence, so a test can model a lease lost
    /// mid-apply: the cluster stops before the next object group. Kept as the whole apply here — the real adapter
    /// checks between groups — so this records that the fence was consulted at all.
    /// </summary>
    public WorkspaceFence? LastFence { get; private set; }

    public Task<string?> CheckAuthorityAsync(CancellationToken cancellationToken) =>
        Task.FromResult(AuthorityRefusal);

    public async Task ApplyAsync(WorkspaceDesiredState desired, WorkspaceFence fence, CancellationToken cancellationToken)
    {
        LastFence = fence;

        if (ApplyThrows is { } failure)
        {
            ApplyThrows = null;
            throw failure;
        }

        Applied.Add(desired);

        if (AfterApply is { } after)
        {
            await after();
        }
    }

    public Task DeleteAsync(string workspaceId, CancellationToken cancellationToken)
    {
        if (DeleteThrows is { } failure)
        {
            DeleteThrows = null;
            throw failure;
        }

        Deleted.Add(workspaceId);
        return Task.CompletedTask;
    }
}
