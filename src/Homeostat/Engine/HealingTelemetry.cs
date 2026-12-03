using System.Diagnostics;
using Homeostat.Diagnostics;
using Homeostat.Healing;
using Homeostat.Signals;

namespace Homeostat.Engine;

/// <summary>The traces and metrics of healing runs (see <see cref="HomeostatDiagnostics"/>).</summary>
internal sealed class HealingTelemetry(TimeProvider timeProvider)
{
    /// <summary>
    /// Whether runs emit traces and metrics. Off in a replay, whose simulated runs must not show up in the process's
    /// telemetry (the instruments are static, shared by every engine in the process).
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Starts the run's activity, if anyone listens, and counts the run.</summary>
    public Activity? StartRun(HealingRun run, string instance)
    {
        if (!Enabled)
        {
            return null;
        }

        var activity = HomeostatDiagnostics.ActivitySource.StartActivity("homeostat.heal");
        activity?.SetTag("homeostat.condition", run.Name);
        if (run.Group is not null)
        {
            activity?.SetTag("homeostat.group", run.Group);
        }

        activity?.SetTag("homeostat.signal.source", run.Trigger.Source);
        activity?.SetTag("homeostat.instance", instance);
        activity?.SetTag("homeostat.run.id", run.Id);
        HomeostatDiagnostics.Runs.Add(1, Tags(run.Name, run.Group));
        return activity;
    }

    /// <summary>Records the run's outcome and duration (since <paramref name="startTimestamp"/>, from the time provider).</summary>
    public void EndRun(HealingRun run, Activity? activity, HealingRunOutcome outcome, long startTimestamp)
    {
        var outcomeName = outcome.ToString();
        if (Enabled)
        {
            var tags = Tags(run.Name, run.Group, new KeyValuePair<string, object?>("outcome", outcomeName));
            HomeostatDiagnostics.Outcomes.Add(1, tags);
            HomeostatDiagnostics.Duration.Record(timeProvider.GetElapsedTime(startTimestamp).TotalSeconds, tags);
        }

        activity?.SetTag("homeostat.outcome", outcomeName);
    }

    /// <summary>Counts an action executed, or one that a dry run would have executed.</summary>
    public void RecordAction(HealingRun run, string step, bool dryRun)
    {
        if (Enabled)
        {
            HomeostatDiagnostics.Actions.Add(1, Tags(run.Name, run.Group, new KeyValuePair<string, object?>("action", step), new KeyValuePair<string, object?>("dry_run", dryRun)));
        }
    }

    /// <summary>
    /// The tags of a run's metrics: the condition, then <paramref name="extra"/>, then the group for a condition in one
    /// (a condition without a group has no group tag at all, as before groups existed).
    /// </summary>
    private static KeyValuePair<string, object?>[] Tags(string condition, string? group, params ReadOnlySpan<KeyValuePair<string, object?>> extra)
    {
        var tags = new KeyValuePair<string, object?>[1 + extra.Length + (group is null ? 0 : 1)];
        tags[0] = new("condition", condition);
        extra.CopyTo(tags.AsSpan(1));
        if (group is not null)
        {
            tags[^1] = new("group", group);
        }

        return tags;
    }
}
