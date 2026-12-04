namespace ForgeFleet.Worker.Tests;

/// <summary>
/// A scripted Control Plane. Each claim returns the next queued answer, so a test states exactly what
/// the Worker is allowed to see instead of standing up a server for behaviour the Worker decides on
/// its own. Records every call so shutdown and fail-closed can be asserted.
/// </summary>
public sealed class FakeLeaseClient : ILeaseClient
{
    private readonly Queue<LeaseAcquisition> _claims = new();

    public List<string> Calls { get; } = [];

    public List<WorkerLease> Released { get; } = [];

    public LeaseCallOutcome HeartbeatOutcome { get; set; } = LeaseCallOutcome.Accepted;

    public bool ReleaseResult { get; set; } = true;

    public int ClaimCount { get; private set; }

    /// <summary>
    /// An optional observer, so a test can record lease calls into the same ordered log as the
    /// registration calls and prove their relative order.
    /// </summary>
    public Action<string>? OnCall { get; set; }

    public void Enqueue(params LeaseAcquisition[] claims)
    {
        foreach (var claim in claims)
        {
            _claims.Enqueue(claim);
        }
    }

    public Task<LeaseAcquisition> ClaimAsync(CancellationToken cancellationToken)
    {
        Calls.Add("claim");
        OnCall?.Invoke("claim");
        ClaimCount++;

        var answer = _claims.Count > 0 ? _claims.Dequeue() : new LeaseAcquisition.NothingAvailable();

        // After the scripted answers run out, keep answering "unavailable" so the loop cannot mistake
        // an exhausted script for work to take.
        return Task.FromResult(answer);
    }

    public Task<(LeaseCallOutcome Outcome, DateTimeOffset? ExpiresAt)> HeartbeatAsync(
        WorkerLease lease,
        CancellationToken cancellationToken)
    {
        Calls.Add("heartbeat");
        OnCall?.Invoke("lease-heartbeat");
        return Task.FromResult<(LeaseCallOutcome, DateTimeOffset?)>(
            (HeartbeatOutcome, lease.ExpiresAt.AddSeconds(15)));
    }

    public Task<bool> ReleaseAsync(WorkerLease lease, CancellationToken cancellationToken)
    {
        Calls.Add("release");
        OnCall?.Invoke("release");
        Released.Add(lease);
        return Task.FromResult(ReleaseResult);
    }
}
