namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Serializes the classes that truncate the shared PostgreSQL schema between tests.
/// </summary>
/// <remarks>
/// <see cref="PostgresFixture"/> is one container shared by every class that names it, and each of those classes calls
/// <c>ResetAsync</c> in its own setup. Two of them running at once means one class's <c>TRUNCATE</c> lands between
/// another's command and its assertion: the console-auth tests failed intermittently, with no row where they had just
/// written one, while passing in isolation and on unloaded runs. The fix is the same one the startup-validation tests
/// use: a non-parallel collection for the tests whose subject is the same database. It is test infrastructure, not a
/// product behaviour.
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleAuthCollection
{
    public const string Name = "Console authentication";

    private ConsoleAuthCollection()
    {
    }
}
