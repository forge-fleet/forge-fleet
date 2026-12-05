namespace ForgeFleet.Worker;

/// <summary>
/// What the Worker may do to one attempt namespace, as the reconciler needs it. A seam, so the
/// create/converge/delete decisions are testable without a cluster, while the real implementation is
/// <see cref="KubernetesWorkspaceCluster"/>. SPEC §16.8, ADR-0028.
/// </summary>
/// <remarks>
/// Every method takes the desired state, not a raw manifest: the Worker applies only fixed templates, so
/// there is no operation here that could apply an arbitrary PodSpec, Secret, or object (SPEC §16.8). The
/// methods are idempotent as a group — a second <see cref="ApplyAsync"/> with the same state converges — so
/// the reconciler can retry a partially applied change without deciding what is missing itself.
/// </remarks>
public interface IWorkspaceCluster
{
    /// <summary>
    /// Ensures the namespace and every object it owns exist and match <paramref name="desired"/>. Creates what
    /// is missing and writes the desired object over what exists, so a retry converges on the template rather
    /// than duplicating. It does not diff a live object against the desired one first — an apply is a `create`
    /// or a `replace`, and the namespace is never adopted from another attempt. A retry with the same state is
    /// idempotent because the template is fixed (SPEC §16.8).
    /// </summary>
    /// <param name="fence">
    /// Checked between object groups, so a Worker that lost the run mid-apply stops before the next mutation
    /// rather than finishing work the new holder will find half-applied. Throws
    /// <see cref="WorkspaceFencedException"/> when it reports the run is no longer held.
    /// </param>
    /// <exception cref="WorkspaceAuthorityDeniedException">
    /// The cluster refuses the create or the correction. The caller must fail closed rather than fall back to
    /// another namespace or a broader scope (SPEC §19, ADR-0028).
    /// </exception>
    /// <exception cref="WorkspaceFencedException">The fence reported the run is no longer held.</exception>
    Task ApplyAsync(WorkspaceDesiredState desired, WorkspaceFence fence, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the namespace and everything in it. Idempotent: a namespace that is already gone, or already
    /// terminating, is success — a reclaim that has begun is not re-started. (SPEC §16.8, LC-13.)
    /// </summary>
    /// <exception cref="WorkspaceAuthorityDeniedException">The cluster refuses the delete.</exception>
    Task DeleteAsync(string workspaceId, CancellationToken cancellationToken);

    /// <summary>
    /// Proves up front that this Worker holds every verb the apply and the delete need — `get`, `create`,
    /// `update`, and `delete` on namespaces, and `get`, `create`, and `update` on the namespaced objects. A
    /// Worker that cannot is unready before it claims anything, rather than discovering it after it holds a run
    /// it cannot provision (SPEC §19, ADR-0028).
    /// </summary>
    /// <returns><see langword="null"/> when every permission is present, or a description of the first missing one.</returns>
    Task<string?> CheckAuthorityAsync(CancellationToken cancellationToken);
}
