using k8s.Models;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// The attempt Job the Worker creates. The assertions are the security properties the example Pod documents and the
/// namespace enforces — non-root at the image's uid, no ServiceAccount token, no privilege escalation, the runtime
/// seccomp profile, the workspace on the attempt's own PVC — plus the one behavioral rule a retry depends on: the Job's
/// name is a pure function of the attempt, so a second pass converges on the same Job rather than starting a second
/// agent (SPEC §16.7, §17 SEC-02, ADR-0028).
/// </summary>
public sealed class WorkspaceAgentJobTests
{
    private const string Image = "ghcr.io/forge-fleet/forge-fleet/agent-pi-dotnet@sha256:0000000000000000000000000000000000000000000000000000000000000000";

    private static WorkspaceAgentOptions AgentEnabled() => new()
    {
        Enabled = true,
        Image = Image,
    };

    private static WorkspaceOptions Workspace() => new()
    {
        Enabled = true,
        StorageClass = "local-path",
        EgressProxy = new WorkspaceEgressProxyOptions { Namespace = "platform", Port = 3128 },
        Gateway = new WorkspaceGatewayOptions { Namespace = "llm-gateway", Port = 8080 },
        Dns = new WorkspaceDnsOptions { Namespace = "kube-system", Port = 53 },
    };

    private static WorkspaceDesiredState Desired(WorkspaceAgentOptions? agent = null) =>
        new WorkspaceTemplate(Workspace(), agent ?? AgentEnabled()).Render(7, "attempt-agent");

    [Fact]
    public void NoAgentIsRenderedWhenTheRuntimeIsNotEnabled()
    {
        // A namespace-only Worker is the existing behaviour: enabling workspace provisioning must not start an image.
        Assert.Null(Desired(new WorkspaceAgentOptions()).Agent);
    }

    [Fact]
    public void TheJobIsNamedFromTheAttemptAndEpoch_SoARequeueIsANewJob()
    {
        // Within one epoch the name is the same, so a reconcile pass reads the Job it created. A higher epoch is a new
        // attempt at the same work and must start a new Job, not read the dead one (SPEC §11.3).
        var first = WorkspaceObjectRenderer.AgentJob(Desired());
        var again = WorkspaceObjectRenderer.AgentJob(Desired());
        var requeued = WorkspaceObjectRenderer.AgentJob(
            new WorkspaceTemplate(Workspace(), AgentEnabled()).Render(7, "attempt-agent", leaseEpoch: 2));

        Assert.Equal(AttemptWorkspaceNames.AgentJob("attempt-agent", 1), first.Metadata.Name);
        Assert.Equal(first.Metadata.Name, again.Metadata.Name);
        Assert.NotEqual(first.Metadata.Name, requeued.Metadata.Name);
        Assert.Equal("2", requeued.Metadata.Labels["forgefleet.io/lease-epoch"]);
    }

    [Fact]
    public void TheJobRunsTheConfiguredImageAsNonRootWithNoApiToken()
    {
        var job = WorkspaceObjectRenderer.AgentJob(Desired());
        var pod = job.Spec.Template.Spec;
        var container = Assert.Single(pod.Containers);

        Assert.Equal(Image, container.Image);
        Assert.False(pod.AutomountServiceAccountToken);
        Assert.True(pod.SecurityContext.RunAsNonRoot);
        Assert.Equal(10001, pod.SecurityContext.RunAsUser);
        Assert.Equal("RuntimeDefault", pod.SecurityContext.SeccompProfile.Type);

        Assert.True(container.SecurityContext.RunAsNonRoot);
        Assert.False(container.SecurityContext.AllowPrivilegeEscalation);
        Assert.Equal(["ALL"], container.SecurityContext.Capabilities.Drop);
    }

    [Fact]
    public void TheJobMountsTheAttemptsOwnWorkspaceAndNothingElse()
    {
        var desired = Desired();
        var job = WorkspaceObjectRenderer.AgentJob(desired);
        var claim = Assert.Single(job.Spec.Template.Spec.Volumes);
        var mount = Assert.Single(Assert.Single(job.Spec.Template.Spec.Containers).VolumeMounts);

        Assert.Equal("workspace", claim.Name);
        Assert.Equal(desired.WorkspacePvc.Name, claim.PersistentVolumeClaim.ClaimName);
        Assert.Equal(desired.Agent!.WorkspacePath, mount.MountPath);
    }

    [Fact]
    public void TheJobGetsNoEnvironmentTheWorkerWouldHaveToKeepASecretIn()
    {
        // Credentials belong to the image's own contract (a mounted Secret, the Supervisor's attempt token). A Worker that
        // injected one here would be a second place they are stored, and a second thing to leak. SPEC §17 SEC-06.
        var container = Assert.Single(WorkspaceObjectRenderer.AgentJob(Desired()).Spec.Template.Spec.Containers);

        Assert.Null(container.Env);
        Assert.Null(container.EnvFrom);
    }

    [Fact]
    public void ATagOnlyImageIsRefusedAtStartup()
    {
        // SEC-08: a tag can be re-pointed, so an attempt would run something nobody pinned. The startup predicate is the
        // one the host validates with, so asserting it here is asserting the startup gate.
        Assert.False(WorkspaceAgentOptions.SatisfiesEnabledRequirements(new WorkspaceAgentOptions
        {
            Enabled = true,
            Image = "ghcr.io/forge-fleet/forge-fleet/agent-pi:latest",
        }));
        Assert.True(WorkspaceAgentOptions.SatisfiesEnabledRequirements(AgentEnabled()));
    }

    [Theory]
    [InlineData("repo@sha256:")]
    [InlineData("repo@sha256:abc")]
    [InlineData("repo@sha256:000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("repo@sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void AMalformedDigestIsNotPinned(string image)
    {
        // The old gate was `Contains("@sha256:")`, which accepted a truncated digest and an empty one — both produce an
        // image that can never resolve. The shape is exactly 64 lowercase hex characters (SEC-08).
        Assert.False(WorkspaceAgentOptions.IsDigestPinned(image));
    }

    [Fact]
    public void AnImageWithTheSwitchOffDoesNotStartAJob()
    {
        // Enabled is the switch and the only one. The template used to treat any non-empty Image as enabled, so an
        // operator's explicit off-value did nothing and a tag-only image could reach a Job through that branch.
        var desired = new WorkspaceTemplate(Workspace(), new WorkspaceAgentOptions
        {
            Enabled = false,
            Image = "ghcr.io/forge-fleet/forge-fleet/agent-pi:latest",
        }).Render(7, "attempt-agent");

        Assert.Null(desired.Agent);
    }

    [Fact]
    public void TheLongestJobNameFitsTheDns1123Limit()
    {
        // The epoch is capped at nine digits and Sanitize reserves that width, so even a 200-character attempt id and the
        // largest epoch produce a name Kubernetes accepts. Before the cap, an epoch of seven digits overflowed.
        var id = new string('a', 200);
        var name = AttemptWorkspaceNames.AgentJob(id, long.MaxValue);

        Assert.True(name.Length <= AttemptWorkspaceNames.MaxNameLength, $"name was {name.Length} characters");
        Assert.EndsWith("-e999999999", name, StringComparison.Ordinal);
    }

    [Fact]
    public void ALimitRangeLimitAboveTheQuotaIsRefusedAtStartup()
    {
        // The Job takes its resources from the LimitRange, so a default larger than the quota is a Job admission refuses
        // after the authority probe passed. The startup predicate catches it instead.
        var options = Workspace();
        options.LimitRange.DefaultMemory = "16Gi";
        options.Quota.LimitsMemory = "8Gi";

        Assert.False(WorkspaceOptions.SatisfiesEnabledRequirements(options));
    }

    [Fact]
    public void ALimitRangeRequestAboveTheQuotaRequestIsRefusedAtStartup()
    {
        // Requests and limits are tracked separately by a quota. The first version of this check compared only the limits,
        // so a request default above `quota.requestsCpu` passed here and the Job was refused as an exceeded quota — then
        // retried forever because the refusal is not an authority denial.
        var options = Workspace();
        options.LimitRange.DefaultRequestCpu = "2";
        options.Quota.RequestsCpu = "1";

        Assert.False(WorkspaceOptions.SatisfiesEnabledRequirements(options));
    }

    [Fact]
    public void AnInvalidAgentSpecIsRefusedBeforeItReachesTheApiServer()
    {
        // A RunAsUser of 0, a relative workspace path or a negative backoff is rejected by the API server at apply, which
        // the provisioner maps to Retry forever. Failing in Validate makes it a startup-shaped failure instead.
        var options = Workspace();
        Assert.Throws<InvalidOperationException>(() => new WorkspaceTemplate(options, new WorkspaceAgentOptions
        {
            Enabled = true,
            Image = Image,
            RunAsUser = 0,
        }).Render(7, "attempt-agent"));
    }
}
