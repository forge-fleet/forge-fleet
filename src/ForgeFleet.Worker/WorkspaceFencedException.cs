namespace ForgeFleet.Worker;

/// <summary>
/// The fence reported that the run is no longer held at the epoch the work was computed for, so the Worker
/// stopped before the next mutation. It is not an error: it is the partitioned-worker case the fence exists to
/// handle, and the caller drops the lease rather than retrying (SPEC §11.3, ADR-0021).
/// </summary>
public sealed class WorkspaceFencedException : Exception
{
    public WorkspaceFencedException()
        : base("The lease was superseded or lapsed before the workspace change completed.")
    {
    }

    public WorkspaceFencedException(string message)
        : base(message)
    {
    }

    public WorkspaceFencedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
