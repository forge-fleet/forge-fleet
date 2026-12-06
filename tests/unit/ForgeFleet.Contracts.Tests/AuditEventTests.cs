using ForgeFleet.Contracts.Audit;

namespace ForgeFleet.Contracts.Tests;

public sealed class AuditEventTests
{
    private static AuditEvent Create(AuditDecision decision) => new()
    {
        AuditEventId = 1,
        ProjectId = 7,
        ActorId = "operator-42",
        Capability = "budget",
        Decision = decision,
        Target = AuditTarget.ForRun(42),
        Reason = AuditDecisionReason.BudgetCapabilityRequired,
        OccurredAt = DateTimeOffset.UnixEpoch,
    };

    [Theory]
    [InlineData(AuditDecision.Allowed, true)]
    [InlineData(AuditDecision.Refused, false)]
    public void IsAllowed_SeparatesTheTwoHalvesOfAnAuthorizationDecision(AuditDecision decision, bool expected)
    {
        // Both halves are recorded, so a consumer must be able to tell "permitted" from "refused" from the
        // row alone rather than from the presence of a reason. SPEC §9.1, LC-08.
        Assert.Equal(expected, Create(decision).IsAllowed);
    }

    [Fact]
    public void Target_IsOptionalForA_PlatformWideDecision()
    {
        // The worker registry read belongs to no project and names no run (ADR-0033), so a decision about
        // it has an empty target rather than an invented one. SPEC §10.
        var auditEvent = Create(AuditDecision.Refused) with { Target = AuditTarget.None };
        Assert.Null(auditEvent.Target.RunId);
        Assert.Null(auditEvent.Target.AttemptId);
    }

    [Fact]
    public void AttemptId_StaysText_BecauseTheGatewayMintsIt()
    {
        // An external identity is not converted to a key this service does not own. SPEC §10.
        var target = AuditTarget.ForAttempt("attempt-1");
        Assert.Equal("attempt-1", target.AttemptId);
        Assert.Null(target.RunId);
    }
}
