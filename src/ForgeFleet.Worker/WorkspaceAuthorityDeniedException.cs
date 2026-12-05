namespace ForgeFleet.Worker;

/// <summary>
/// The cluster refused a namespace operation this Worker needed — typically RBAC denied
/// <c>create</c>/<c>delete</c> on <c>namespaces</c>. It is a distinct exception because the Worker's response
/// is specific: it must not fall back to an existing namespace, <c>default</c>, or a broader scope, it must
/// mark itself unready and take no new work (SPEC §19, ADR-0028).
/// </summary>
public sealed class WorkspaceAuthorityDeniedException : Exception
{
    public WorkspaceAuthorityDeniedException(string message)
        : base(message)
    {
    }

    public WorkspaceAuthorityDeniedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
