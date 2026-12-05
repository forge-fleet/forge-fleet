namespace ForgeFleet.Worker;

/// <summary>What the Worker should do with an existing namespace for this attempt.</summary>
public enum AdoptionDecision
{
    /// <summary>The namespace says it belongs to this attempt; leave or correct it as the labels require.</summary>
    Adopt,

    /// <summary>The namespace says it belongs to another attempt; refuse, never rewrite.</summary>
    Refuse,

    /// <summary>The namespace carries no attempt label; correct its labels to the template.</summary>
    Correct,
}
