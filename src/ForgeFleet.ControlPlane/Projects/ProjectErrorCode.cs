namespace ForgeFleet.ControlPlane.Projects;

/// <summary>
/// The stable codes the project endpoints put in a problem response's <c>reason</c> extension, so a
/// client branches on a value it can pin instead of on prose. SPEC §16.3.
/// </summary>
public enum ProjectErrorCode
{
    /// <summary>A required field was absent or blank. SPEC §16.3.</summary>
    RequiredFieldMissing,

    /// <summary>A value is longer than the stored column. SPEC §16.3.</summary>
    FieldTooLong,

    /// <summary>A value carries a control character the text column cannot store. SPEC §16.3.</summary>
    InvalidCharacter,

    /// <summary>The body named a field the server refuses, such as an owner or an id. SPEC §9.1, §16.3.</summary>
    UnsupportedField,
}
