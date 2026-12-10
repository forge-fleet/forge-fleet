using System.Diagnostics;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Observability;
using ForgeFleet.ControlPlane.Observability;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The trace half of SPEC §16.11: a span on an existing endpoint carries <c>traceId</c>, <c>runId</c>, and
/// <c>attemptId</c>, and its attributes are drawn only from the one allowlist the metric labels also use —
/// so a token, a prompt, or a full event payload can never be attached. Runs without a database because the
/// attribute set is the contract under test.
/// </summary>
public sealed class ObservabilityActivityTests
{
    [Fact]
    public void Annotate_CarriesTraceRunAndAttempt()
    {
        using var source = new ActivitySource("forgefleet-tests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "forgefleet-tests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = source.StartActivity("request");
        Assert.NotNull(activity);

        var run = Run();
        ObservabilityActivity.Annotate(activity, run);

        Assert.Equal(activity.TraceId.ToHexString(), activity.GetTagItem(ObservabilityAttributes.TraceId.Key));
        Assert.Equal(run.RunId, activity.GetTagItem(ObservabilityAttributes.RunId.Key));
        Assert.Equal(run.AttemptId, activity.GetTagItem(ObservabilityAttributes.AttemptId.Key));
        Assert.Equal(run.TaskId, activity.GetTagItem(ObservabilityAttributes.TaskId.Key));
    }

    [Fact]
    public void Annotate_AttachesOnlyAllowlistedAttributes()
    {
        using var source = new ActivitySource("forgefleet-tests-allowlist");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "forgefleet-tests-allowlist",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = source.StartActivity("request");
        Assert.NotNull(activity);

        ObservabilityActivity.Annotate(activity, Run());
        ObservabilityActivity.AnnotateCommand(activity, runId: 1, commandId: 7);

        var allowed = ObservabilityAttributes.All.Select(a => a.Key).ToHashSet(StringComparer.Ordinal);
        Assert.All(activity.TagObjects, tag => Assert.Contains(tag.Key, allowed));

        // The three things §16.11 forbids in telemetry are never an attribute key here.
        Assert.DoesNotContain(activity.TagObjects, tag =>
            tag.Key.Contains("token", StringComparison.OrdinalIgnoreCase)
            || tag.Key.Contains("prompt", StringComparison.OrdinalIgnoreCase)
            || tag.Key.Contains("payload", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Allowlist_IsTheClosedSetOfMetricAndSpanDimensions()
    {
        // Enumerated so adding a dimension is a visible change in one place, and every entry carries both a
        // span key and a metric label. SPEC §16.11.
        var expected = new[]
        {
            "trace.id",
            "run.id",
            "attempt.id",
            "task.id",
            "command.id",
            "run.state",
            "run.outcome",
            "run.cleanup_status",
            "command.delivery_status",
            "lease.end_reason",
        };

        Assert.Equal(expected, ObservabilityAttributes.All.Select(a => a.Key));
        Assert.All(ObservabilityAttributes.All, a => Assert.False(string.IsNullOrWhiteSpace(a.Label)));
        Assert.Equal(ObservabilityAttributes.All.Count, ObservabilityAttributes.All.Select(a => a.Key).Distinct().Count());
        Assert.Equal(ObservabilityAttributes.All.Count, ObservabilityAttributes.All.Select(a => a.Label).Distinct().Count());
    }

    private static AgentRun Run()
    {
        var now = DateTimeOffset.UtcNow;
        var run = new AgentRun
        {
            RunId = 42,
            ProjectId = 1,
            TaskId = 1,
            RequirementsRevision = 1,
            RepositoryUrl = "https://github.com/acme/repo.git",
            Branch = "main",
            Instruction = "do the work",
            AgentId = "developer",
            AttemptId = "attempt-42",
            Deadline = now.AddHours(1),
            CreatedAt = now,
        };

        run.AdvanceLeaseEpoch();
        run.TryTransition(AgentRunState.Starting, now);
        run.TryTransition(AgentRunState.Running, now);
        return run;
    }
}
