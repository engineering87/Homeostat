using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Homeostat.Conditions;
using Homeostat.Healing;
using Homeostat.Persistence;
using Microsoft.Extensions.Logging;

namespace Homeostat.Engine;

/// <summary>
/// Whether a plan may run: the pause, the healing group's pause and maintenance windows, the suppressions, and the plan
/// state (cooldown with backoff, hold after a rejection), checked against the cache on every triggering signal and
/// against the store before a run starts. Also whether a running plan must stop before its next step.
/// </summary>
internal sealed class RunAdmission
{
    // Another instance (or an operator) may lift a hold, so a cached hold is trusted only for a while.
    private static readonly TimeSpan HeldRecheckInterval = TimeSpan.FromMinutes(1);

    private readonly HomeostatOptions _options;
    private readonly IHomeostatStore _store;
    private readonly IHomeostatControl _control;
    private readonly ConditionSet _conditions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly StoreFailureLog _storeFailures;

    // Last known plan state (see PlanStateCache).
    private readonly ConcurrentDictionary<string, PlanState> _knownState;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _heldReadAt;

    // Plans whose condition cleared, while the reset is being written to the store.
    private readonly ConcurrentDictionary<string, byte> _pendingResets = new(StringComparer.Ordinal);

    // Reads of the plan state that may outlive the wait for them, per plan key (see InFlight).
    private readonly InFlight<PlanState> _stateReads = new();

    // Built once per plan: asked for on every triggering signal.
    private readonly ConditionalWeakTable<HealingPlan, string> _stateKeys = new();

    public RunAdmission(
        HomeostatOptions options,
        IHomeostatStore store,
        IHomeostatControl control,
        ConditionSet conditions,
        PlanStateCache planStates,
        TimeProvider timeProvider,
        ILogger logger,
        StoreFailureLog storeFailures)
    {
        _options = options;
        _store = store;
        _control = control;
        _conditions = conditions;
        _knownState = planStates.Known;
        _heldReadAt = planStates.HeldReadAt;
        _timeProvider = timeProvider;
        _logger = logger;
        _storeFailures = storeFailures;
    }

    /// <summary>Key of a plan in the store: shared for cluster plans, per instance otherwise.</summary>
    public string StateKey(HealingPlan plan)
        => plan.Scope == PlanScope.Cluster
            ? plan.ConditionName
            : _stateKeys.GetValue(plan, p => $"{_options.InstanceId}/{p.ConditionName}");

    /// <summary>Effective cooldown, with backoff.</summary>
    public TimeSpan EffectiveCooldown(HealingPlan plan, PlanState state)
    {
        var cooldown = plan.Cooldown ?? _options.DefaultCooldown;
        if (plan.CooldownBackoff <= 1 || state.ConsecutiveFailures <= 0)
        {
            return cooldown;
        }

        // The backoff only ever lengthens the cooldown, even with a maximum set below it.
        var max = plan.MaxCooldown is { } configured && configured > cooldown ? configured : cooldown;
        var ticks = cooldown.Ticks * Math.Pow(plan.CooldownBackoff, Math.Min(state.ConsecutiveFailures, 64));
        return ticks >= max.Ticks ? max : TimeSpan.FromTicks((long)ticks);
    }

    /// <summary>The effective cooldown of the plan, from its last known state.</summary>
    public TimeSpan KnownCooldown(HealingPlan plan)
        => EffectiveCooldown(plan, _knownState.TryGetValue(StateKey(plan), out var known) ? known : PlanState.Empty);

    /// <summary>
    /// The checks made on every triggering signal, without the store: the pause, the suppressions and the last known plan
    /// state. <c>false</c> when the plan must not start; the reason is logged at debug level.
    /// </summary>
    public bool MayStart(ConditionDefinition definition, HealingPlan plan)
    {
        // Runs for every triggering signal of an active condition, also during a cooldown or a pause: the debug logs
        // below are guarded, so nothing is allocated for them when debug logging is off.
        var name = definition.Name;
        if (IsPaused(definition.Group))
        {
            // Debug: an active condition reports this on every triggering signal while paused.
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                if (_control.IsPaused)
                {
                    _logger.LogDebug("Condition {Condition} is active, but Homeostat is paused.", name);
                }
                else
                {
                    _logger.LogDebug("Condition {Condition} is active, but its healing group {Group} is paused.", name, definition.Group);
                }
            }
            return false;
        }

        if (_conditions.FindActiveSuppressor(definition) is { } cause)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Condition {Condition} is active, but suppressed by {Cause}.", name, cause);
            }
            return false;
        }

        var key = StateKey(plan);
        var now = _timeProvider.GetUtcNow();
        if (_knownState.TryGetValue(key, out var known)
            && !(known.Held && (!_heldReadAt.TryGetValue(key, out var readAt) || now - readAt >= HeldRecheckInterval))
            && Blocked(plan, known, now, describe: _logger.IsEnabled(LogLevel.Debug)) is { } reason)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Condition {Condition}: not starting, {Reason}.", name, reason);
            }
            return false;
        }

        return true;
    }

    /// <summary>
    /// Reads the plan state from the store and checks it, just before the run: <c>false</c> when the plan must not run
    /// (cooldown, hold, or the store unavailable: fail closed, without the cooldown a run could repeat too soon).
    /// </summary>
    public async Task<bool> ConfirmAsync(HealingPlan plan, string key, CancellationToken cancellationToken)
    {
        var name = plan.ConditionName;
        PlanState state;
        try
        {
            // One read per plan at a time: a read abandoned at its timeout and still running (a store that blocks a
            // thread) is not started again by every triggering signal; the plan fails closed until it ends.
            if (_stateReads.IsRunning(key))
            {
                throw new TimeoutException("The previous read of the plan state, abandoned at its timeout, has not returned yet.");
            }

            state = await _stateReads.Start(key, () => _store.GetPlanStateAsync(key, cancellationToken).AsTask())
                .WaitAsync(SharedControl.WriteTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _storeFailures.Log(name, ex, "Condition {Condition}: the store is unavailable; not starting the plan.");
            return false;
        }

        if (_pendingResets.ContainsKey(key) && _knownState.TryGetValue(key, out var pending)
            && (plan.Scope != PlanScope.Cluster || string.Equals(state.LastRunBy, _options.InstanceId, StringComparison.Ordinal)))
        {
            // The reset of a clear is still being written: trust the local view for the fields it changes. For a
            // cluster plan only when this instance ran it last, as the reset itself requires.
            state = state with { Held = pending.Held, ConsecutiveFailures = pending.ConsecutiveFailures };
        }

        _knownState[key] = state;
        _heldReadAt[key] = _timeProvider.GetUtcNow();
        if (Blocked(plan, state, _timeProvider.GetUtcNow()) is { } reason)
        {
            _logger.LogDebug("Condition {Condition}: not starting, {Reason}.", name, reason);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Resets the plan state when the condition clears: a plan held after a rejection may run again, and the cooldown
    /// backoff restarts. Applied to the cache at once; returns the write to the store, which runs in the background,
    /// or <c>null</c> for a condition without a plan.
    /// </summary>
    public Task? ResetOnClear(ConditionDefinition definition)
    {
        if (definition.Plan is not { } plan)
        {
            return null;
        }

        // For a cluster plan, only the instance that ran the plan last resets it: one recovered instance must not lift
        // a rejection or a backoff that concerns the whole cluster.
        var key = StateKey(plan);
        var update = new PlanStateUpdate
        {
            Failures = FailureCountChange.Reset,
            Held = false,
            OnlyIfLastRunBy = plan.Scope == PlanScope.Cluster ? _options.InstanceId : null,
        };

        // Apply the reset locally at once, so a triggering signal that follows the clear is not blocked by stale state.
        _pendingResets[key] = 0;
        _knownState.AddOrUpdate(key, PlanState.Empty, (_, state) => update.ApplyTo(state));

        return Task.Run(async () =>
        {
            try
            {
                _knownState[key] = await SharedControl.Bounded(() => _store.UpdatePlanStateAsync(key, update, CancellationToken.None), SharedControl.WriteTimeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Condition {Condition}: could not reset the plan state in the store.", definition.Name);
            }
            finally
            {
                _pendingResets.TryRemove(key, out _);
            }
        });
    }

    /// <summary>
    /// How the run must end before step <paramref name="index"/>, or <c>null</c> to go on: Homeostat or the run's group
    /// paused, the condition suppressed, or cleared.
    /// </summary>
    public HealingRunOutcome? StopBeforeStep(HealingRun run, int index)
    {
        var tracker = run.Tracker;
        var name = tracker.Definition.Name;
        var group = run.Group;

        if (_control.IsPaused)
        {
            _logger.LogWarning("Condition {Condition}: Homeostat was paused, stopping before step {Step}.", name, index + 1);
            return HealingRunOutcome.Paused;
        }

        // The run's group, and the condition's current one if a reload moved it meanwhile: stopping is the safe direction.
        var current = tracker.Definition.Group;
        if (group is not null && IsPaused(group) || current is not null && !string.Equals(current, group, StringComparison.Ordinal) && IsPaused(current))
        {
            _logger.LogWarning(
                "Condition {Condition}: healing group {Group} was paused, stopping before step {Step}.",
                name, group is not null && IsPaused(group) ? group : current, index + 1);
            return HealingRunOutcome.Paused;
        }

        if (_conditions.FindActiveSuppressor(tracker.Definition) is { } cause)
        {
            _logger.LogWarning("Condition {Condition}: suppressed by {Cause}, stopping before step {Step}.", name, cause, index + 1);
            return HealingRunOutcome.Suppressed;
        }

        if (tracker.Snapshot().Status != ConditionStatus.Active)
        {
            _logger.LogInformation("Condition {Condition}: cleared before step {Step}; nothing more to do.", name, index + 1);
            return HealingRunOutcome.ConditionCleared;
        }

        return null;
    }

    /// <summary>
    /// Whether the plans of a condition in <paramref name="group"/> are paused: the global pause, and for a condition in a
    /// group its group's pause and maintenance windows, which behave exactly like the global ones for that group.
    /// </summary>
    private bool IsPaused(string? group) => group is null ? _control.IsPaused : _control.IsGroupPaused(group);

    /// <summary>Why the plan cannot start now, or <c>null</c>; without <paramref name="describe"/>, a reason that is not formatted.</summary>
    private string? Blocked(HealingPlan plan, PlanState state, DateTimeOffset now, bool describe = true)
    {
        if (state.Held)
        {
            return "its plan is held after a rejected approval";
        }

        if (state.LastRunEndedAt is { } ended)
        {
            var cooldown = EffectiveCooldown(plan, state);
            if (now - ended < cooldown)
            {
                return describe ? $"cooldown until {ended + cooldown:O}" : "cooldown";
            }
        }

        return null;
    }
}
