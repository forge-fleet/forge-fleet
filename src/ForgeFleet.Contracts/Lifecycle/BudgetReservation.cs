namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// A hold on budget: settle it with actual usage, or release it (which returns the
/// remainder rather than keeping it). Settling or releasing twice is a programming
/// error, not a no-op. SPEC §15.2.
/// </summary>
public sealed class BudgetReservation
{
    private RunBudget? _owner;

    internal BudgetReservation(RunBudget owner, long inputTokens, long outputTokens)
    {
        _owner = owner;
        InputTokens = inputTokens;
        OutputTokens = outputTokens;
    }

    public long InputTokens { get; }
    public long OutputTokens { get; }

    public bool IsOpen => _owner is not null;

    public void Settle(long? actualInput, long? actualOutput) => Close(b => b.Settle(this, actualInput, actualOutput));

    public void Release() => Close(b => b.Settle(this, 0, 0));

    private void Close(Action<RunBudget> action)
    {
        var owner = _owner ?? throw new InvalidOperationException("Reservation has already been closed.");
        _owner = null;
        action(owner);
    }
}
