namespace ForgeFleet.LlmGateway.Tests;

/// <summary>
/// A clock the test moves by hand, so token expiry is deterministic without waiting.
/// </summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now = _now.Add(delta);
}
