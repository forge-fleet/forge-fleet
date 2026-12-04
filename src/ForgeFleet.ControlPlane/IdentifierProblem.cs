namespace ForgeFleet.ControlPlane;

/// <summary>
/// Why a stored identifier is unacceptable. Every case here is one the PostgreSQL column would
/// reject deep in a transaction — a <c>22001</c> for length, a <c>22021</c> for a control character —
/// so an endpoint checks first and answers <c>400</c> rather than letting a <c>500</c> escape.
/// SPEC §12.3, §16.3.
/// </summary>
public enum IdentifierProblem
{
    /// <summary>The value is absent or only whitespace. SPEC §12.3.</summary>
    Missing,

    /// <summary>The value is longer than <see cref="Persistence.ControlPlaneDbContext.MaxIdentifierLength"/>.</summary>
    TooLong,

    /// <summary>The value carries a control character the text column cannot store. SPEC §16.3.</summary>
    ControlCharacter,
}
