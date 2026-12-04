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
    public void LengthIsJudgedOnTheStoredValue_SoPaddingCannotOverflowTheColumn()
    {
        // A value that trims to the column width is storable; only the stored length matters.
        var padded = "  " + new string('w', ControlPlaneDbContext.MaxIdentifierLength) + "  ";

        Assert.Equal(
            new string('w', ControlPlaneDbContext.MaxIdentifierLength),
            IdentifierRules.Normalize(padded, out var problem));
        Assert.Null(problem);
    }

    [Fact]
    public void WhitespacePaddingThatTrimsClean_IsNotARefusedControlCharacter()
    {
        // A trailing tab or newline is both a C0 control character and whitespace Trim removes. Judged
        // on the stored value, so a value that is stored clean is accepted — otherwise the run API would
        // refuse an identifier it used to trim and keep. SPEC §12.3.
        Assert.Equal("task", IdentifierRules.Normalize("task\n", out var problem));
        Assert.Null(problem);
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
