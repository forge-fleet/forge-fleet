using ForgeFleet.ControlPlane.Persistence;

namespace ForgeFleet.ControlPlane;

/// <summary>
/// The one boundary check for an identifier that becomes a bounded text column, shared so the run API,
/// the worker API, and any future caller cannot disagree about what the database can store. A value the
/// column would reject is a <c>400</c> at the edge rather than a <c>500</c> from the insert.
/// SPEC §12.3, §16.3.
/// </summary>
/// <remarks>
/// Control characters are judged on the raw value wherever they appear. Length is judged on the value
/// that will be stored, because padding that the caller's route trims cannot overflow the column and
/// refusing it would tighten an API for no gain. A route where the value *is* the identity (the worker
/// id) additionally refuses a non-canonical padded form, because there the raw and trimmed forms must
/// not both address one row.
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

        // PostgreSQL's UTF-8 text type refuses a NUL or another control character (22021). Padding is
        // harmless and is trimmed, but a control character anywhere in the value is not to write.
        if (value.AsSpan().IndexOfAnyInRange('\0', '\u001f') >= 0
            || value.Contains('\u007f', StringComparison.Ordinal))
        {
            problem = IdentifierProblem.ControlCharacter;
            return null;
        }

        var stored = value.Trim();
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
