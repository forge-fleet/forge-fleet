using System.Diagnostics;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Observability;

namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// Adds the allowlisted correlation attributes to the current request's span. Every value comes from the
/// table in <see cref="ObservabilityAttributes"/>, so a dimension cannot be attached to a trace without also
/// being a metric label — and nothing outside that set is ever emitted, which is what keeps a token, a
/// prompt, or a full event payload out of a span (SPEC §16.11).
/// </summary>
/// <remarks>
/// A no-op when no listener is attached: reading <see cref="Activity.Current"/> costs nothing and the
/// calls stay unconditional at the endpoints instead of each one branching on tracing being enabled.
/// </remarks>
public static class ObservabilityActivity
{
    /// <summary>
    /// Records the trace id, run, attempt, and task of <paramref name="run"/>, plus the closed-vocabulary
    /// facts a slow run is diagnosed from: its state, outcome, and cleanup progress. SPEC §16.11, §19.2.
    /// </summary>
    public static void Annotate(Activity? activity, AgentRun run)
    {
        ArgumentNullException.ThrowIfNull(run);

        if (activity is null)
        {
            return;
        }

        activity.SetTag(ObservabilityAttributes.TraceId.Key, activity.TraceId.ToHexString());
        activity.SetTag(ObservabilityAttributes.RunId.Key, run.RunId);
        activity.SetTag(ObservabilityAttributes.AttemptId.Key, run.AttemptId);
        activity.SetTag(ObservabilityAttributes.TaskId.Key, run.TaskId);
        activity.SetTag(ObservabilityAttributes.State.Key, run.State.ToString());

        if (run.Outcome is { } outcome)
        {
            activity.SetTag(ObservabilityAttributes.Outcome.Key, outcome.ToString());
        }

        activity.SetTag(ObservabilityAttributes.CleanupStatus.Key, run.CleanupStatus.ToString());
    }

    /// <summary>
    /// Records the trace id and the run and command a request is about, for a path that has the ids but has
    /// not materialized the run — the submission response is one such case. SPEC §16.11.
    /// </summary>
    public static void AnnotateCommand(Activity? activity, long runId, long commandId)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag(ObservabilityAttributes.TraceId.Key, activity.TraceId.ToHexString());
        activity.SetTag(ObservabilityAttributes.RunId.Key, runId);
        activity.SetTag(ObservabilityAttributes.CommandId.Key, commandId);
    }
}
