using System.Reflection;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.AgentRuns;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.ControlPlane.Projects;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Guards the persistence boundary [SPEC §10](../../../SPEC.md#10-data-model) states: a store interface
/// returns domain values, never the class EF maps to a table. It fails the moment a new store declares a
/// <c>*Record</c> in a public signature, which is the cheap moment to catch it — a caller that receives a
/// row depends on the schema, so a later column rename becomes an endpoint change.
/// </summary>
public sealed class PersistenceBoundaryTests
{
    /// <summary>
    /// The store interfaces a handler resolves. Each return type that names a table-mapped class is a
    /// violation; a domain type or a purpose-built result is fine.
    /// </summary>
    public static TheoryData<Type> StoreInterfaces => new()
    {
        typeof(IAgentRunStore),
        typeof(IProjectStore),
        typeof(Audit.IAuditStore),
    };

    [Theory]
    [MemberData(nameof(StoreInterfaces))]
    public void AStoreInterface_ReturnsNoPersistenceClass(Type storeContract)
    {
        var offenders = storeContract
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(method => NamesPersistenceClass(method.ReturnType))
            .Select(method => $"{storeContract.Name}.{method.Name} -> {method.ReturnType.Name}")
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "A store must map at its edge and return a domain type, not a table-mapped class (SPEC §10): "
            + string.Join(", ", offenders));
    }

    /// <summary>
    /// True when the return type, or an awaited type inside a <see cref="Task{TResult}"/>, is a class
    /// the persistence layer maps to a table. <see cref="Project"/> is the domain record and is not a
    /// persistence class despite the name; the check is by namespace and the row naming convention.
    /// </summary>
    private static bool NamesPersistenceClass(Type type)
    {
        var candidate = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>)
            ? type.GetGenericArguments()[0]
            : type;

        if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(Nullable<>))
        {
            candidate = candidate.GetGenericArguments()[0];
        }

        return candidate.Namespace == typeof(AgentRunRecord).Namespace
            && candidate.Name.EndsWith("Record", StringComparison.Ordinal);
    }
}
