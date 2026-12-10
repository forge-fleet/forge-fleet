namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The stable codes the run endpoints put in a problem response's <c>reason</c> extension, so a
/// client branches on a value it can pin instead of on prose that may be reworded. Every rejection,
/// conflict, and request-validation refusal appears here; the enum is the wire vocabulary, the
/// per-case reasons are the internal decision. SPEC §12.3.
/// </summary>
public enum AgentRunErrorCode
{
    /// <summary>No run exists with that id. SPEC §12.3.</summary>
    RunNotFound,

    /// <summary>The task does not exist in the caller's project. SPEC §12.3, ADR-0030.</summary>
    TaskNotFound,

    /// <summary>The task has a newer requirements revision than the run requested. SPEC §11.1.</summary>
    RequirementsRevisionSuperseded,

    /// <summary>
    /// The task has no requirements revision with the requested number. The revision is unknown rather than
    /// superseded, so the create is <c>404</c>. SPEC §11.1, §12.3.
    /// </summary>
    RequirementsRevisionNotFound,

    /// <summary>The requested task revision already has a run. SPEC §11.1, §16.4.</summary>
    TaskRevisionAlreadyHasRun,

    /// <summary>The task is not in a state that accepts a run. SPEC §11.1.</summary>
    TaskNotReady,

    /// <summary>The attempt already has a run and this create is not a replay of it. SPEC §10, §16.4.</summary>
    AttemptAlreadyHasRun,

    /// <summary>The attempt's run is past its deadline, so it cannot be replayed or reused. SPEC §3.</summary>
    ReplayOfExpiredRun,

    /// <summary>The requested deadline is not in the future, so the run would be born expired. SPEC §3.</summary>
    DeadlineNotInFuture,

    /// <summary>A required field or the idempotency key was absent or blank. SPEC §12.3.</summary>
    RequiredFieldMissing,

    /// <summary>A required field or the idempotency key is longer than the stored maximum. SPEC §12.3.</summary>
    FieldTooLong,

    /// <summary>
    /// A field carries a control character, such as a NUL, that the text column cannot store.
    /// Refused here so it is an explicit <c>400</c> rather than a database encoding error. SPEC §16.3.
    /// </summary>
    InvalidCharacter,

    /// <summary>A deadline or duration was supplied in a form the endpoint cannot accept. SPEC §3.</summary>
    InvalidDeadline,

    /// <summary>
    /// The body carried a field the endpoint refuses, such as a client-supplied <c>state</c> or
    /// <c>version</c>. Reported rather than ignored, so a client cannot believe it set it.
    /// SPEC §9.1, §16.3.
    /// </summary>
    UnsupportedField,
}
