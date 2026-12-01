namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// The answer to "may this request reserve?". <see cref="Next"/> is the state to persist: on a
/// refusal it equals the state that was asked, so a store that writes unconditionally records
/// nothing new. SPEC §15.2.
/// </summary>
public readonly record struct BudgetDecision(bool IsAllowed, RunBudgetState Next);
