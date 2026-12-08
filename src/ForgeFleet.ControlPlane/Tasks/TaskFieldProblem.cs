using ForgeFleet.Contracts.Tasks;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// What is wrong with a task field, so the endpoint maps one closed set of problems onto its stable
/// error codes instead of restating the same <c>switch</c> per field. SPEC §16.3.
/// </summary>
public enum TaskFieldProblem
{
    /// <summary>The value was absent or blank. SPEC §16.3.</summary>
    Missing,

    /// <summary>The value is longer than the bound this API accepts. SPEC §16.3.</summary>
    TooLong,

    /// <summary>The value carries a character the stored column cannot hold. SPEC §16.3.</summary>
    InvalidCharacter,
}
