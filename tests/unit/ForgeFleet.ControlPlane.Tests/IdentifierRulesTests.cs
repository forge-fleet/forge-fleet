using ForgeFleet.ControlPlane.Persistence;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The boundary between an identifier and the text column that stores it. Every case here is one the
/// insert would reject with a <c>500</c>, so the rule that turns it into a <c>400</c> is tested
/// directly, not only through one endpoint. SPEC §12.3, §16.3.
/// </summary>
public sealed class IdentifierRulesTests
{
    [Fact]
    public void AnOrdinaryIdentifier_IsAccepted()
    {
        Assert.Null(IdentifierRules.Check("worker-local"));
    }

    [Fact]
    public void AnIdentifierAtTheColumnWidth_IsAccepted()
    {
        Assert.Null(IdentifierRules.Check(new string('w', ControlPlaneDbContext.MaxIdentifierLength)));
    }

    [Fact]
    public void OneCharacterPastTheColumnWidth_IsTooLong()
    {
        Assert.Equal(
            IdentifierProblem.TooLong,
            IdentifierRules.Check(new string('w', ControlPlaneDbContext.MaxIdentifierLength + 1)));
    }

    [Fact]
    public void PaddingInsideTheWidth_IsNormalizedAway()
    {
        // Incidental padding is not part of the identity, so it normalizes to the trimmed form.
        Assert.Equal("worker-local", IdentifierRules.Normalize("  worker-local  ", out var problem));
        Assert.Null(problem);
    }

    [Fact]
    public void PaddingCannotCarryAValuePastTheColumnWidth()
    {
        // Length is judged on the raw value: a route that stores what it was sent would otherwise
        // insert 203 characters from a value that trims to 200 and surface a 22001 as a 500.
        var padded = "  " + new string('w', ControlPlaneDbContext.MaxIdentifierLength) + "  ";

        Assert.Equal(IdentifierProblem.TooLong, IdentifierRules.Check(padded));
        Assert.Null(IdentifierRules.Normalize(padded, out _));
    }

    [Fact]
    public void AControlCharacter_IsRefused()
    {
        Assert.Equal(IdentifierProblem.ControlCharacter, IdentifierRules.Check("worker\0a"));
        Assert.Equal(IdentifierProblem.ControlCharacter, IdentifierRules.Check("worker\ta"));
        Assert.Equal(IdentifierProblem.ControlCharacter, IdentifierRules.Check("worker\u007fa"));
    }

    [Fact]
    public void AnAbsentOrBlankIdentifier_IsMissing()
    {
        Assert.Equal(IdentifierProblem.Missing, IdentifierRules.Check(null));
        Assert.Equal(IdentifierProblem.Missing, IdentifierRules.Check("   "));
    }
}
