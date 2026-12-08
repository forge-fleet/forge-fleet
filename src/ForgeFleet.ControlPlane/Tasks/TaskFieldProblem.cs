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

    /// <summary>
    /// The value carries a control character this API refuses. For an instruction that is U+0000 only, which
    /// a <c>text</c> column cannot store; for an identifier it is the control range the identifier rules
    /// reject as a product choice. SPEC §16.3.
    /// </summary>
    InvalidCharacter,
}
