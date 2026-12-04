namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// A clock the test can move. The expiry behaviour under test is a comparison against
/// <see cref="TimeProvider.GetUtcNow"/>, so a test that waited on the wall clock would be slow and
/// flaky; advancing this proves the same path deterministically.
/// </summary>
public sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now = _now.Add(delta);
}
