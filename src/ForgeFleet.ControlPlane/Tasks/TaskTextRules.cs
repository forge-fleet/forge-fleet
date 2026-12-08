using ForgeFleet.Contracts.Tasks;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// The bounds the task endpoints apply to the fields of an intake body, shared so validation and the
/// columns cannot disagree. A value the column cannot store is a <c>400</c> at the edge rather than a
/// <c>500</c> from the insert. SPEC §11.4, §16.3.
/// </summary>
/// <remarks>
/// An instruction is prose, not an identifier: it may contain newlines and tabs, and it is stored
/// verbatim as untrusted text (SPEC §11.4). Only a NUL — which a PostgreSQL <c>text</c> column cannot
/// hold — is refused. The length bound is a product limit so one instruction cannot bloat the row.
/// </remarks>
public static class TaskTextRules
{
    /// <summary>The longest instruction this API accepts.</summary>
    public const int MaxInstructionLength = 20_000;

    /// <summary>
    /// The instruction as it should be stored, or <see langword="null"/> with <paramref name="problem"/>
    /// set. It is returned exactly as supplied — leading, trailing, and interior whitespace included —
    /// because a revision is the operator's own text and the audit of what an agent was told cannot be a
    /// reformatted copy of it. A value that is only whitespace still has nothing to instruct with and is
    /// refused. SPEC §11.4.
    /// </summary>
    public static string? NormalizeInstruction(string? instruction, out TaskFieldProblem? problem)
    {
        problem = null;

        if (string.IsNullOrWhiteSpace(instruction))
        {
            problem = TaskFieldProblem.Missing;
            return null;
        }

        if (instruction.Contains('\0', StringComparison.Ordinal))
        {
            problem = TaskFieldProblem.InvalidCharacter;
            return null;
        }

        if (instruction.Length > MaxInstructionLength)
        {
            problem = TaskFieldProblem.TooLong;
            return null;
        }

        return instruction;
    }

    /// <summary>
    /// The stored form of a repository URL or branch, or <see langword="null"/> with
    /// <paramref name="problem"/> set. Both are bounded identifiers, so they use the same rules as the
    /// run API's identifiers.
    /// </summary>
    public static string? NormalizeIdentifier(string? value, out TaskFieldProblem? problem)
    {
        var normalized = IdentifierRules.Normalize(value, out var identifierProblem);
        problem = identifierProblem switch
        {
            null => null,
            IdentifierProblem.Missing => TaskFieldProblem.Missing,
            IdentifierProblem.TooLong => TaskFieldProblem.TooLong,
            IdentifierProblem.ControlCharacter => TaskFieldProblem.InvalidCharacter,
            _ => throw new InvalidOperationException(
                $"Unhandled identifier problem {identifierProblem.Value}."),
        };

        return normalized;
    }
}
