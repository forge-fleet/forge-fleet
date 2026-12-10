namespace ForgeFleet.Worker.Tests;

/// <summary>
/// The adopt-or-refuse decision for an existing namespace. With the digest in the name a collision should not
/// happen, but adopting another attempt's namespace would be a takeover and a data mix once a Job exists, so the
/// check is the second line of defense and is asserted here (SPEC §17, ADR-0028).
/// </summary>
public sealed class WorkspaceAdoptionTests
{
    private static WorkspaceDesiredState Desired() =>
        new WorkspaceTemplate(new WorkspaceOptions
        {
            Enabled = true,
            StorageClass = "local-path",
            EgressProxy = new WorkspaceEgressProxyOptions { Namespace = "platform", Port = 3128 },
            Gateway = new WorkspaceGatewayOptions { Namespace = "llm-gateway", Port = 8080 },
            Dns = new WorkspaceDnsOptions { Namespace = "kube-system", Port = 53 },
        }, new WorkspaceAgentOptions()).Render(1, "attempt-1");

    [Fact]
    public void ANamespaceForThisAttempt_IsAdopted()
    {
        var desired = Desired();

        var adoption = WorkspaceAdoption.Decide(desired, desired.Labels);

        Assert.Equal(AdoptionDecision.Adopt, adoption.Decision);
    }

    [Fact]
    public void ANamespaceForAnotherAttempt_IsRefused_NotAdopted()
    {
        var desired = Desired();
        var labels = desired.Labels.ToDictionary(pair => pair.Key, pair => pair.Value);
        labels[WorkspaceAdoption.AttemptIdLabel] = WorkspaceLabels.For(1, "attempt-other").AttemptLabel;

        var adoption = WorkspaceAdoption.Decide(desired, labels);

        Assert.Equal(AdoptionDecision.Refuse, adoption.Decision);
        Assert.NotNull(adoption.ExistingAttemptId);
    }

    [Fact]
    public void ANamespaceWithNoAttemptLabel_IsCorrected_NotRefused()
    {
        var desired = Desired();
        var labels = desired.Labels
            .Where(pair => pair.Key != WorkspaceAdoption.AttemptIdLabel)
            .ToDictionary(pair => pair.Key, pair => pair.Value);

        var adoption = WorkspaceAdoption.Decide(desired, labels);

        Assert.Equal(AdoptionDecision.Correct, adoption.Decision);
    }
}
