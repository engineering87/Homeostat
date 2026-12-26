using System.Collections.Concurrent;
using Homeostat.Conditions;
using Homeostat.Coordination;
using Homeostat.Healing;
using Homeostat.Persistence;
using Homeostat.Signals;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Homeostat.Engine;

/// <summary>
/// Executes healing plans under the configured guardrails. The runner orchestrates a run; its parts are
/// <see cref="RunAdmission"/> (whether a plan may run), <see cref="ClusterLeaseKeeper"/> (cluster plans),
/// <see cref="ApprovalGate"/>, <see cref="ActionBudgets"/>, <see cref="StepExecutor"/> (one step: action, verifier,
/// compensation, with <see cref="SwitchClaims"/>), <see cref="RunRecorder"/> and <see cref="HealingTelemetry"/>. They all
/// log through the runner's logger, so every log entry of a run keeps the <c>Homeostat.Engine.HealingRunner</c> category.
/// </summary>
/// <remarks>
/// The semaphore is intentionally not disposed: runs may outlive the host shutdown timeout, and a
/// <see cref="SemaphoreSlim"/> whose wait handle is never used holds no unmanaged resources.
/// </remarks>
internal sealed class HealingRunner
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly HomeostatOptions _options;
    private readonly IHomeostatStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<HealingRunner> _logger;
    private readonly SemaphoreSlim _concurrency;
    private readonly Guardrails.HealingGroups _groups;

    private readonly RunAdmission _admission;
    private readonly ClusterLeaseKeeper _leases;
    private readonly ApprovalGate _approvalGate;
    private readonly ActionBudgets _budgets;
    private readonly StepExecutor _steps;
    private readonly RunRecorder _recorder;
    private readonly HealingTelemetry _telemetry;

    // One entry per running plan; the value identifies the run, so a run only ever removes its own entry.
    private readonly ConcurrentDictionary<string, object> _running = new(StringComparer.Ordinal);

    // Runs, and the resets of a cleared condition: what WhenIdleAsync waits for. Not the timers of a hold or of a kept
    // lease, which last as long as the hold or the cooldown: the host's shutdown and a replay must not wait for them
    // (they end when the host stops).
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();

    public HealingRunner(
        IServiceScopeFactory scopeFactory,
        IOptions<HomeostatOptions> options,
        IHomeostatStore store,
        IHomeostatCoordinator coordinator,
        IHomeostatControl control,
        ObserverNotifier notifier,
        ConditionSet conditions,
        HomeostatApprovals approvals,
        SwitchOwnership ownership,
        TimeProvider timeProvider,
        ILogger<HealingRunner> logger,
        HomeostatSwitches switches,
        PlanStateCache planStates,
        Guardrails.HealingGroups groups)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _store = store;
        _timeProvider = timeProvider;
        _logger = logger;
        _groups = groups;
        _concurrency = new SemaphoreSlim(_options.MaxConcurrentHealings, _options.MaxConcurrentHealings);

        var storeFailures = new StoreFailureLog(logger, timeProvider);
        _telemetry = new HealingTelemetry(timeProvider);
        _admission = new RunAdmission(_options, store, control, conditions, planStates, timeProvider, logger, storeFailures);
        _leases = new ClusterLeaseKeeper(coordinator, _options, timeProvider, logger, storeFailures);
        _approvalGate = new ApprovalGate(approvals, notifier, _options, timeProvider, logger, storeFailures);
        _budgets = new ActionBudgets(store, _options, timeProvider, logger, storeFailures);
        _steps = new StepExecutor(_options, _budgets, new SwitchClaims(switches, ownership, timeProvider, logger), _telemetry, timeProvider, logger);
        _recorder = new RunRecorder(store, notifier, _options, planStates, logger);
    }

    /// <summary>
    /// Whether runs emit traces and metrics. Off in a replay, whose simulated runs must not show up in the process's
    /// telemetry (the instruments are static, shared by every engine in the process).
    /// </summary>
    internal bool TelemetryEnabled
    {
        get => _telemetry.Enabled;
        set => _telemetry.Enabled = value;
    }

    /// <summary>
    /// Starts a healing run in the background unless guardrails prevent it.
    /// Returns <c>true</c> if a run may start (the cooldown and the cluster lease are checked in the background).
    /// </summary>
    public bool TryStart(ConditionTracker tracker, Signal trigger, CancellationToken stoppingToken)
    {
        var definition = tracker.Definition;
        var name = definition.Name;
        var plan = definition.Plan;

        if (plan is null)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Condition {Condition} has no healing plan.", name);
            }
            return false;
        }

        if (!_admission.MayStart(definition, plan))
        {
            return false;
        }

        var run = new object();
        if (!_running.TryAdd(name, run))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("A healing run for condition {Condition} is already in progress.", name);
            }
            return false;
        }

        Track(Task.Run(() => StartAsync(tracker, plan, trigger, run, stoppingToken), CancellationToken.None));
        return true;
    }

    /// <summary>
    /// Called when the condition clears: a plan held after a rejection may run again, and the cooldown backoff restarts.
    /// </summary>
    public void OnConditionCleared(ConditionDefinition definition)
    {
        if (_admission.ResetOnClear(definition) is { } resetting)
        {
            Track(resetting);
        }
    }

    /// <summary>Completes when all in-flight runs (and plan state resets) have finished.</summary>
    public Task WhenIdleAsync() => Task.WhenAll(_inFlight.Keys);

    /// <summary>Effective cooldown, with backoff.</summary>
    internal TimeSpan EffectiveCooldown(HealingPlan plan, PlanState state) => _admission.EffectiveCooldown(plan, state);

    // Counted by WhenIdleAsync until it ends.
    private void Track(Task task)
    {
        _inFlight.TryAdd(task, 0);
        _ = task.ContinueWith(t => _inFlight.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>The background part of a start: the cluster lease, the plan state in the store, then the run.</summary>
    private async Task StartAsync(ConditionTracker tracker, HealingPlan plan, Signal trigger, object run, CancellationToken cancellationToken)
    {
        var name = plan.ConditionName;

        // The group as the run starts: its guardrails and label stay the run's even if a reload moves the condition.
        var group = tracker.Definition.Group;

        // Every log entry of the run carries its group (the message templates stay as documented). Only for a condition
        // in a group: nothing changes for the others.
        using var groupScope = group is null ? null : _logger.BeginScope(new GroupLogScope(group));
        IHomeostatLease? lease = null;
        CancellationTokenSource? runCts = null;
        try
        {
            if (plan.Scope == PlanScope.Cluster)
            {
                lease = await _leases.TryAcquireAsync(name, cancellationToken).ConfigureAwait(false);
                if (lease is null)
                {
                    return;
                }
            }

            var key = _admission.StateKey(plan);
            if (!await _admission.ConfirmAsync(plan, key, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            // A cluster run stops before its next step if the lease may have been lost.
            runCts = lease is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Lost);
            var saved = await RunAsync(tracker, plan, trigger, key, run, group, runCts?.Token ?? cancellationToken, cancellationToken).ConfigureAwait(false);
            if (!saved && lease is not null && !lease.Lost.IsCancellationRequested)
            {
                // The cooldown exists only in this instance's memory: releasing the lease now would let another
                // instance run the plan again at once. Keep holding it for the cooldown instead.
                _leases.KeepForCooldown(lease, _admission.KnownCooldown(plan), name, cancellationToken);
                lease = null;
            }

            if (lease is not null && lease.Lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Condition {Condition}: the cluster lease was lost during the run, which was stopped.", name);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Condition {Condition}: could not start the plan.", name);
        }
        finally
        {
            runCts?.Dispose();
            if (lease is not null)
            {
                await _leases.ReleaseAsync(lease, name).ConfigureAwait(false);
            }

            _running.TryRemove(new KeyValuePair<string, object>(name, run));
        }
    }

    /// <summary>
    /// Runs the plan and records the outcome; <c>false</c> when the plan state could not be saved. The run stops with
    /// <c>cancellationToken</c> (the host stopping, or for a cluster run the lease lost); what outlives the run (the hold
    /// of a switch) stops only with <c>hostStopping</c>.
    /// </summary>
    private async Task<bool> RunAsync(
        ConditionTracker tracker, HealingPlan plan, Signal trigger, string key, object runSlot, string? group,
        CancellationToken cancellationToken, CancellationToken hostStopping)
    {
        var startedAt = _timeProvider.GetUtcNow();
        var startTimestamp = _timeProvider.GetTimestamp();

        // The group's guardrails as the run starts (none for a condition without a group, or in a group not configured).
        var run = new HealingRun(tracker, plan, trigger, key, group, _groups.Get(group), hostStopping);
        var outcome = HealingRunOutcome.Failed;
        var held = false;

        using var activity = _telemetry.StartRun(run, _options.InstanceId);
        var slot = new ConcurrencySlot(_concurrency, run.Guardrails?.Concurrency);
        try
        {
            await slot.AcquireAsync(cancellationToken).ConfigureAwait(false);
            (outcome, held) = await ExecutePlanAsync(run, slot, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Anything raised while the host is stopping is a consequence of the shutdown.
            outcome = HealingRunOutcome.Canceled;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Healing run for condition {Condition} failed unexpectedly.", run.Name);
            outcome = HealingRunOutcome.Failed;
        }
        finally
        {
            _telemetry.EndRun(run, activity, outcome, startTimestamp);
            slot.Release();
        }

        var result = new HealingRunResult
        {
            RunId = run.Id,
            ConditionName = run.Name,
            Group = group,
            Instance = _options.InstanceId,
            Outcome = outcome,
            Steps = run.Steps.ToArray(),
            StartedAt = startedAt,
            CompletedAt = _timeProvider.GetUtcNow(),
        };

        // Persist before notifying, so a test or an operator who sees the run also sees its cooldown.
        var saved = await _recorder.SaveAsync(run, result, held).ConfigureAwait(false);

        // Free the slot before observers hear about the run, so a new triggering signal can start the next one.
        _running.TryRemove(new KeyValuePair<string, object>(run.Name, runSlot));
        _recorder.RunCompleted(result);
        return saved;
    }

    /// <summary>The steps of this run: the declared order, or the learned one for an adaptive plan.</summary>
    private async Task<IReadOnlyList<HealingStep>> OrderStepsAsync(HealingPlan plan, CancellationToken cancellationToken)
    {
        if (plan.AdaptiveMinimumAttempts is not { } minimum || _options.RunHistorySize <= 0)
        {
            return plan.Steps;
        }

        IReadOnlyList<HealingRunRecord> history;
        try
        {
            history = await SharedControl.Bounded(() => _store.GetRecentRunsAsync(_options.RunHistorySize, cancellationToken), SharedControl.WriteTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Condition {Condition}: run history unavailable; declared step order.", plan.ConditionName);
            return plan.Steps;
        }

        IReadOnlyList<HealingStep> ordered;
        try
        {
            ordered = AdaptiveOrder.Order(plan.Steps, history, plan.ConditionName, minimum);
        }
        catch (Exception ex)
        {
            // A history the order cannot be learned from (a malformed record) is no reason not to heal.
            _logger.LogWarning(ex, "Condition {Condition}: the run history could not be read for the step order; declared step order.", plan.ConditionName);
            return plan.Steps;
        }

        if (!ordered.SequenceEqual(plan.Steps))
        {
            _logger.LogInformation("Condition {Condition}: steps ordered by measured success: {Steps}.",
                plan.ConditionName, string.Join(", ", ordered.Select(s => s.Name)));
        }

        return ordered;
    }

    /// <summary>The run's steps, in order, until one heals or the run must stop; the outcome, and whether the plan is now held.</summary>
    private async Task<(HealingRunOutcome Outcome, bool Held)> ExecutePlanAsync(HealingRun run, ConcurrencySlot slot, CancellationToken cancellationToken)
    {
        var name = run.Name;
        var planSteps = await OrderStepsAsync(run.Plan, cancellationToken).ConfigureAwait(false);

        if (_options.DryRun)
        {
            for (var i = 0; i < planSteps.Count; i++)
            {
                if (planSteps[i].RequiresApproval)
                {
                    _logger.LogWarning(
                        "[dry-run] Condition {Condition}: step {Step}/{Total} would request approval, then execute {Action}.",
                        name, i + 1, planSteps.Count, planSteps[i].Name);
                }
                else
                {
                    _logger.LogWarning(
                        "[dry-run] Condition {Condition}: step {Step}/{Total} would execute {Action}.",
                        name, i + 1, planSteps.Count, planSteps[i].Name);
                }

                _telemetry.RecordAction(run, planSteps[i].Name, dryRun: true);
            }

            return (HealingRunOutcome.DryRun, false);
        }

        for (var i = 0; i < planSteps.Count; i++)
        {
            var step = planSteps[i];

            if (_admission.StopBeforeStep(run, i) is { } stop)
            {
                return (stop, false);
            }

            if (step.RequiresApproval)
            {
                // Waiting for a person must not block the other plans: give the concurrency slots back meanwhile (the
                // global one, then the group's), and take them again in the usual order (the group's, then the global one).
                slot.Release();
                var approval = await _approvalGate.WaitAsync(run, i, planSteps.Count, step, cancellationToken).ConfigureAwait(false);
                await slot.AcquireAsync(cancellationToken).ConfigureAwait(false);

                // First of all, and even while paused or suppressed: a person's "no" must not be asked again after the
                // resume. If the condition cleared meanwhile there is nothing to hold.
                if (approval == ApprovalStatus.Rejected && run.Tracker.Snapshot().Status == ConditionStatus.Active)
                {
                    _logger.LogWarning(
                        "Condition {Condition}: plan held after the rejection; it will run again only after the condition clears.", name);
                    return (HealingRunOutcome.NotApproved, true);
                }

                // The world may have changed while waiting (cleared, paused, suppressed).
                if (_admission.StopBeforeStep(run, i) is { } stopAfterApproval)
                {
                    return (stopAfterApproval, false);
                }

                if (approval != ApprovalStatus.Approved)
                {
                    // Expired, withdrawn, or rejected just as the condition cleared.
                    return (HealingRunOutcome.NotApproved, false);
                }
            }

            if (await _budgets.ConsumeAsync(run, cancellationToken).ConfigureAwait(false) is { } refused)
            {
                return (refused, false);
            }

            // Disposed when the step ends, or, if an action or a verifier was abandoned at its timeout and still runs,
            // once it ends: its services must not be disposed under it.
            await using var scope = new StepScope(_scopeFactory.CreateAsyncScope(), _logger);
            var (result, stillRunning) = await _steps.ExecuteAsync(run, i, planSteps.Count, step, scope, cancellationToken).ConfigureAwait(false);
            _recorder.StepCompleted(run, result);

            if (!result.Succeeded)
            {
                if (stillRunning)
                {
                    // The change is half done and may still be applied, uncompensated: escalating would act on top of it.
                    // A person was asked to look (decision H2); the run ends here.
                    return (HealingRunOutcome.Failed, false);
                }

                continue;
            }

            switch (result.Verification)
            {
                case VerificationOutcome.Healed:
                    _logger.LogInformation("Condition {Condition}: healed by {Action}.", name, step.Name);
                    return (HealingRunOutcome.Healed, false);

                case VerificationOutcome.Inconclusive:
                    _logger.LogWarning(
                        "Condition {Condition}: verification after {Action} was inconclusive; not escalating further.",
                        name, step.Name);
                    return (HealingRunOutcome.Inconclusive, false);

                case VerificationOutcome.NotHealed:
                    _logger.LogWarning("Condition {Condition}: {Action} did not heal the condition.", name, step.Name);
                    break;
            }
        }

        _logger.LogError(
            "Condition {Condition}: all {Count} healing steps were tried without success. Manual intervention required.",
            name, planSteps.Count);
        return (HealingRunOutcome.NotHealed, false);
    }
}
