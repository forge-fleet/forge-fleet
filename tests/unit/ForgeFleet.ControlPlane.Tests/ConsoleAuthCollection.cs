namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Serializes the classes that truncate the shared PostgreSQL schema between tests.
/// </summary>
/// <remarks>
/// The three classes share one container through <see cref="ICollectionFixture{TFixture}"/>, and each truncates the
/// schema in its own setup. Sharing the container is what makes a <c>TRUNCATE</c> from one class able to land between
/// another's write and its assertion, so the collection is non-parallel: the serialization and the shared container are
/// one decision, and a per-class fixture would be a different (slower) one. The console-auth tests failed
/// intermittently, with no row where they had just written one, while passing in isolation and on unloaded runs. It is
/// test infrastructure, not a product behaviour.
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleAuthCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "Console authentication";

    private ConsoleAuthCollection()
    {
    }
}
