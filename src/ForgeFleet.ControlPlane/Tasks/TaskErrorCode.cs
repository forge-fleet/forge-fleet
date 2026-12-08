namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// The stable codes the task endpoints put in a problem response's <c>reason</c> extension, so a client
/// branches on a value it can pin instead of on prose. SPEC §16.3.
/// </summary>
public enum TaskErrorCode
{
    /// <summary>A required field was absent or blank. SPEC §16.3.</summary>
    RequiredFieldMissing,

    /// <summary>A value is longer than the bound this API accepts. SPEC §16.3.</summary>
    FieldTooLong,

    /// <summary>
    /// A value carries a control character this API refuses. A NUL is unstorable in any of the columns; the
    /// rest of the range is refused on an identifier as a product rule, not because the column cannot hold
    /// it. SPEC §16.3.
    /// </summary>
    InvalidCharacter,

    /// <summary>The body named a field the server refuses, such as an id or a state. SPEC §16.3.</summary>
    UnsupportedField,
}
