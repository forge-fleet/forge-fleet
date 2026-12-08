namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Serializes the tests that build a host only to watch startup fail.
/// </summary>
/// <remarks>
/// <see cref="Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory{TEntryPoint}"/> starts the host through
/// its deferred-host machinery: the exception from <c>Program</c> is captured as the entry point unwinds,
/// not returned to the caller. Two factories doing that at the same time on a loaded runner surface as
/// <c>ObjectDisposedException</c> from the factory instead of the validation failure the test asserted —
/// which is what CI reported intermittently as "Cannot access a disposed object" while the same test
/// passed in isolation and on every unloaded run. Disabling parallelization for this collection makes the
/// capture single-threaded, which is the property these tests need; it is test infrastructure, not a
/// product behavior. SPEC §19.
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class StartupValidationCollection
{
    public const string Name = "Startup validation";

    private StartupValidationCollection()
    {
    }
}
