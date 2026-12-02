using System.Collections.Concurrent;
using Homeostat.Conditions;
using Homeostat.Healing;
using Homeostat.Persistence;
using Microsoft.Extensions.Logging;

namespace Homeostat.Engine;

/// <summary>
/// Records what a run did: each step's result for the observers, then the outcome in the plan state (cooldown, backoff,
/// hold) and in the run history, then the run for the observers.
/// </summary>
internal sealed class RunRecorder(
    IHomeostatStore store,
    ObserverNotifier notifier,
    HomeostatOptions options,
    PlanStateCache planStates,
    ILogger logger)
{
    private readonly ConcurrentDictionary<string, PlanState> _knownState = planStates.Known;

    /// <summary>Adds a step's result to the run and tells the observers.</summary>
    public void StepCompleted(HealingRun run, HealingStepResult result)
    {
        run.Steps.Add(result);
        notifier.Notify(o => o.OnStepCompleted(result));
    }

    /// <summary>Tells the observers that the run completed.</summary>
    public void RunCompleted(HealingRunResult result) => notifier.Notify(o => o.OnRunCompleted(result));

    /// <summary>
    /// Saves the run's outcome in the plan state and the run history; <c>false</c> when the plan state could not be
    /// saved (its cooldown then exists only in this instance's memory). <paramref name="held"/>: the plan is held after
    /// a rejected approval.
    /// </summary>
    public async Task<bool> SaveAsync(HealingRun run, HealingRunResult result, bool held)
    {
        var name = run.Name;
        var key = run.StateKey;
        var outcome = result.Outcome;
        var saved = true;

        // Use a fresh token: the outcome of a run canceled by the shutdown is still worth recording. Real time, enough
        // for the three writes below (each bounded by the write timeout).
        using var persistCts = new CancellationTokenSource(3 * SharedControl.WriteTimeout);
        var failed = outcome is HealingRunOutcome.NotHealed or HealingRunOutcome.Inconclusive or HealingRunOutcome.Failed;
        var update = new PlanStateUpdate
        {
            LastRunEndedAt = result.CompletedAt,
            LastRunBy = options.InstanceId,
            Failures = outcome == HealingRunOutcome.Healed ? FailureCountChange.Reset
                : failed ? FailureCountChange.Increment
                : FailureCountChange.Keep,
            Held = held ? true : null,
        };

        // A run stopped before its first step (the condition cleared, Homeostat paused or the run suppressed between the
        // start and step 1) took no action: it neither starts the cooldown nor becomes the plan's last run. Starting a
        // run already checks the pause and the suppression, so this cannot repeat on every signal; the other outcomes
        // without a step (budget exhausted, not approved, dry-run) keep the cooldown, which keeps them from repeating.
        var nothingDone = run.Steps.Count == 0
            && outcome is HealingRunOutcome.ConditionCleared or HealingRunOutcome.Paused or HealingRunOutcome.Suppressed;
        if (!nothingDone)
        {
            try
            {
                _knownState[key] = await SharedControl.Bounded(() => store.UpdatePlanStateAsync(key, update, persistCts.Token), SharedControl.WriteTimeout, persistCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Keep the cooldown locally at least, so the plan does not repeat at once.
                _knownState[key] = update.ApplyTo(_knownState.TryGetValue(key, out var known) ? known : PlanState.Empty);
                logger.LogError(ex, "Condition {Condition}: could not save the plan state.", name);
                saved = false;
            }
        }

        // The condition cleared while the outcome was being saved: the reset that the clear wrote may have landed first,
        // and this hold or failure count would then outlive the episode it belongs to.
        if (saved && (update.Held == true || update.Failures == FailureCountChange.Increment)
            && run.Tracker.Snapshot().Status != ConditionStatus.Active)
        {
            try
            {
                var reset = new PlanStateUpdate { Held = false, Failures = FailureCountChange.Reset, OnlyIfLastRunBy = options.InstanceId };
                _knownState[key] = await SharedControl.Bounded(() => store.UpdatePlanStateAsync(key, reset, persistCts.Token), SharedControl.WriteTimeout, persistCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Condition {Condition}: cleared during the run, but its plan state could not be reset.", name);
            }
        }

        try
        {
            await SharedControl.Bounded(() => store.AppendRunAsync(HealingRunRecord.From(result, options.InstanceId), options.RunHistorySize, persistCts.Token), SharedControl.WriteTimeout, persistCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Condition {Condition}: could not record the run in the history.", name);
        }

        return saved;
    }
}
