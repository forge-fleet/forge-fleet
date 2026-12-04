using ForgeFleet.ControlPlane.Persistence;

namespace ForgeFleet.ControlPlane;

/// <summary>
/// The one boundary check for an identifier that becomes a bounded text column, shared so the run API
/// and the worker API cannot disagree about what the database can store. A value past the column
/// width, or one carrying a control character, is a <c>400</c> at the edge rather than a <c>500</c>
/// from the insert. SPEC §12.3, §16.3.
/// </summary>
public static class IdentifierRules
{
    /// <summary>
    /// What is wrong with <paramref name="value"/>, judged on the value that would be stored (its
    /// trimmed form), or <see langword="null"/> when it is acceptable.
    /// </summary>
    public static IdentifierProblem? Check(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return IdentifierProblem.Missing;
        }

        var stored = value.Trim();

        if (stored.Length > ControlPlaneDbContext.MaxIdentifierLength)
        {
            return IdentifierProblem.TooLong;
        }

        // PostgreSQL's UTF-8 text type refuses a NUL or another control character (22021). Incidental
        // padding is harmless and is trimmed, but a control character inside the value is not to write.
        if (stored.AsSpan().IndexOfAnyInRange('\0', '\u001f') >= 0
            || stored.Contains('\u007f', StringComparison.Ordinal))
        {
            return IdentifierProblem.ControlCharacter;
        }

        return null;
    }
}
