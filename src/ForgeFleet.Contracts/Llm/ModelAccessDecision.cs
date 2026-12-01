namespace ForgeFleet.Contracts.Llm;

/// <summary>
/// Outcome of evaluating a <see cref="ModelAccessGrant"/> against a request. A closed
/// result type rather than an exception or a nullable: a refusal is an expected answer,
/// not an error. SPEC LLM-01, §16.3.
/// </summary>
public readonly record struct ModelAccessDecision
{
    private ModelAccessDecision(bool isAllowed, ModelAccessDenial denial)
    {
        IsAllowed = isAllowed;
        Denial = denial;
    }

    public bool IsAllowed { get; }

    public ModelAccessDenial Denial { get; }

    public static ModelAccessDecision Allow() => new(true, ModelAccessDenial.None);

    public static ModelAccessDecision Deny(ModelAccessDenial denial)
    {
        if (denial == ModelAccessDenial.None)
        {
            throw new ArgumentOutOfRangeException(
                nameof(denial),
                denial,
                "A denial needs a reason other than None.");
        }

        return new ModelAccessDecision(false, denial);
    }
}
