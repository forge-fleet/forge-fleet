using ForgeFleet.ControlPlane.Persistence;

namespace ForgeFleet.ControlPlane;

/// <summary>
/// The one boundary check for an identifier that becomes a bounded text column, shared so the run API,
/// the worker API, and any future caller cannot disagree about what the database can store. A value the
/// column would reject is a <c>400</c> at the edge rather than a <c>500</c> from the insert.
/// SPEC §12.3, §16.3.
/// </summary>
/// <remarks>
/// Both checks are judged on the value that will be stored — the caller's trimmed form — because padding
/// a route trims cannot overflow the column, and a value that is stored clean should not be refused.
/// Only a NUL is unstorable in a <c>text</c> column; the other control characters are refused as a
/// product choice, so an identifier never stores an invisible character. A route where the value *is*
/// the identity (the worker id) additionally refuses a non-canonical padded form, because there the raw
/// and trimmed forms must not both address one row.
/// </remarks>
public static class IdentifierRules
{
    /// <summary>
    /// The value that may be stored, or <see langword="null"/> with <paramref name="problem"/> set to
    /// what is wrong with it. The returned value is trimmed, so callers store the normalized form and
    /// compare identity on it rather than on the raw input.
    /// </summary>
    public static string? Normalize(string? value, out IdentifierProblem? problem)
    {
        problem = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            problem = IdentifierProblem.Missing;
            return null;
        }

        // Judged on the stored (trimmed) value, so a value that is stored clean is not refused. A NUL
        // is unstorable in a PostgreSQL text column (22021); the other control characters are storable,
        // and refusing them is a product choice — an identifier that is stored with an invisible
        // character is a value nobody typed on purpose.
        var stored = value.Trim();
        if (stored.AsSpan().IndexOfAnyInRange('\0', '\u001f') >= 0
            || stored.Contains('\u007f', StringComparison.Ordinal))
        {
            problem = IdentifierProblem.ControlCharacter;
            return null;
        }

        if (stored.Length > ControlPlaneDbContext.MaxIdentifierLength)
        {
            problem = IdentifierProblem.TooLong;
            return null;
        }

        return stored;
    }

    /// <summary>What is wrong with <paramref name="value"/>, or <see langword="null"/> when acceptable.</summary>
    public static IdentifierProblem? Check(string? value)
    {
        Normalize(value, out var problem);
        return problem;
    }
}
