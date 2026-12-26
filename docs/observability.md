# Observability

This page lists what Homeostat logs, the traces and metrics it emits, the runtime state you can read in code, and how
to react to its events with your own observers. It is for the people who operate and monitor an application that uses
Homeostat.

## Logs

Every log category starts with `Homeostat.`, so one filter on that prefix covers them all. The main ones are
`Homeostat.Engine.HomeostatEngine` (conditions), `Homeostat.Engine.HealingRunner` (runs),
`Homeostat.Detectors.DetectorHost` (detectors), `Homeostat.Engine.ObserverNotifier` (observers),
`Homeostat.Configuration.ConditionReloader` (configuration reloads), `Homeostat.Redis.RedisCoordinator` (leases) and
`Homeostat.Notifications.EventSinkHost<...>` (event sinks such as the audit log and the webhook, with the sink type
as the generic argument).

| Level | Message | Meaning |
|---|---|---|
| Warning | `Condition {Condition} is active (source {Source}, severity {Severity}).` | A condition activated |
| Information | `Condition {Condition} cleared.` | A condition returned to inactive |
| Information | `Condition {Condition} is suppressed by {Cause}: not healing while {Cause} is active.` | Activated while its cause is active |
| Information | `Condition {Condition} cleared: switch {Switch} turned off.` | Switch reset on clear |
| Warning | `[dry-run] Condition {Condition}: step {Step}/{Total} would execute {Action}.` | Dry-run decision |
| Warning | `[dry-run] Condition {Condition}: step {Step}/{Total} would request approval, then execute {Action}.` | Dry-run decision for an approval step |
| Warning | `Condition {Condition}: step {Step}/{Total} {Action} is waiting for approval {ApprovalId} until {ExpiresAt}.` | Approval requested |
| Warning | `Condition {Condition}: approval {ApprovalId} for {Action} granted by {By}.` | Approved |
| Warning | `Condition {Condition}: approval {ApprovalId} for {Action} rejected by {By}.` | Rejected; the run stops |
| Warning | `Condition {Condition}: plan held after the rejection; it will run again only after the condition clears.` | Plan held |
| Information | `Condition {Condition}: approval {ApprovalId} for {Action} withdrawn.` | Condition cleared or application stopping |
| Error | `Condition {Condition}: approval {ApprovalId} for {Action} expired. Manual intervention required.` | Nobody answered |
| Warning | `Condition {Condition}: executing step {Step}/{Total} {Action}.` | An action is starting |
| Information | `Condition {Condition}: healed by {Action}.` | Verified recovery |
| Warning | `Condition {Condition}: {Action} did not heal the condition.` | Escalating |
| Warning | `Condition {Condition}: verification after {Action} was inconclusive; not escalating further.` | Stopped for lack of evidence |
| Error | `Condition {Condition}: {Action} timed out.` | Action exceeded its timeout |
| Error | `Condition {Condition}: {Action} threw an exception.` | Action failed |
| Error | `Condition {Condition}: all {Count} healing steps were tried without success. Manual intervention required.` | Plan exhausted |
| Error | `Condition {Condition}: action budget exhausted ({Max} actions per {Window}). Manual intervention required.` | Budget exhausted |
| Error | `Condition {Condition}: action budget of group '{Group}' exhausted ({Max} actions per {Window}). Manual intervention required.` | The budget of the condition's [healing group](guardrails.md#budget-per-group) is exhausted |
| Warning | `Condition {Condition}: Homeostat was paused, stopping before step {Step}.` | Paused during a run |
| Warning | `Condition {Condition}: healing group {Group} was paused, stopping before step {Step}.` | The condition's group was paused (or one of its maintenance windows opened) during a run |
| Warning | `Condition {Condition}: suppressed by {Cause}, stopping before step {Step}.` | Cause activated during a run |
| Error | `Condition {Condition}: verification after {Action} threw an exception.` | A verifier failed; the step is inconclusive |
| Error | `Condition {Condition}: the verifier after {Action} returned {Value}, which is not a VerificationOutcome; treated as Inconclusive.` | A verifier returned an undefined value |
| Error | `Healing run for condition {Condition} failed unexpectedly.` | Unexpected error |
| Information | `Condition {Condition}: cleared before step {Step}; nothing more to do.` | Run ended with `ConditionCleared` |
| Error | `Condition {Condition} failed to evaluate a signal from {Source}.` | A trigger or clear predicate threw |
| Information | `Homeostat started in dry-run: actions are logged, not executed. Conditions: {Conditions}, with a healing plan: {Plans}.` | Once at startup, with dry-run on |
| Information | `Homeostat started with dry-run off: actions are executed. Conditions: {Conditions}, with a healing plan: {Plans}.` | Once at startup, with dry-run off |
| Warning | `Homeostat started without any registered condition.` | Configuration issue |
| Information | `Healing group {Group} is configured, but no condition is in it yet.` | `ConfigureGroup` for a group no condition uses (once at startup) |
| Warning | `Healing group {Group} paused on this instance; the store will take the pause when it answers.` | A group pause made while the store is unavailable |
| Warning | `Healing group {Group} is paused, but no condition or ConfigureGroup on this instance uses it: check the name.` | A pause of a group this instance does not know (not refused: the group may come from configuration or another instance) |
| Information | `Healing group {Group} resumed{By}.` | A group resumed |
| Warning | `Healing group {Group} was not resumed: a later pause of the group is in the store.` | A group resume refused in decision order |
| Error | `Detector {Detector} failed.` | A detector threw |
| Error | `Healing observer {Observer} threw an exception.` | An observer threw |
| Debug | `Condition {Condition} is active, but Homeostat is paused.` | Kill switch on |
| Debug | `Condition {Condition} is active, but its healing group {Group} is paused.` | The group's pause or one of its maintenance windows |
| Debug | `Condition {Condition} is active, but suppressed by {Cause}.` | Retry skipped while the cause is active |
| Debug | `Condition {Condition}: not starting, {Reason}.` | Cooldown, backoff or hold |
| Debug | `Condition {Condition}: the plan is running on another instance.` | `OncePerCluster()` lease taken |
| Warning | `Condition {Condition}: {Action} did not heal or failed; compensating with {Undo}.` | Compensation |
| Error | `Condition {Condition}: compensating action {Undo} failed.` | Compensation failed |
| Error | `Condition {Condition}: the store is unavailable; not starting the plan.` | Fail closed (Error at most once a minute per condition, Debug otherwise) |
| Error | `Condition {Condition}: the store is unavailable; the action budget cannot be checked.` | Fail closed (same rate limit) |
| Error | `Condition {Condition}: the store is unavailable; the action budget of its healing group cannot be checked.` | Fail closed (same rate limit) |
| Error | `Condition {Condition}: the coordinator is unavailable; not starting the cluster plan.` | Fail closed for an `OncePerCluster()` plan (same rate limit) |
| Error | `Condition {Condition}: could not save the plan state.` | Store write failed |
| Warning | `Condition {Condition}: could not record the run in the history.` | Store write failed |
| Warning | `The Homeostat health check could not read the store.` | The health check reports Degraded; the error is only in the log (Warning at most once a minute, Debug otherwise) |
| Information | `Homeostat conditions reloaded from configuration ({Count} conditions).` | [Configuration](configuration.md) change applied |
| Error | `The Homeostat configuration is not valid; keeping the previous conditions.` | Configuration change rejected |
| Warning | `The Homeostat lease {Lease} was lost; another instance may take over.` | Redis lease taken over during a run |
| Warning | `The Homeostat lease {Lease} could not be renewed in time; another instance may take over.` | Redis unreachable for a whole lease duration |
| Warning | `Condition {Condition}: the cluster lease was lost during the run, which was stopped.` | Run ended `Canceled` |
| Information | `Condition {Condition} was removed from configuration: switch {Switch} turned off.` | Configuration change |
| Warning | `{Sink} could not deliver a {Kind} event for condition {Condition}.` | A sink (audit log, webhook, incident or chat notifier) failed |
| Warning | `{Sink} stopped before delivering all queued events.` | Shutdown timeout reached |
| Warning | `{Sink} dropped {Count} event(s) raised after the application stopped.` | Late events |
| Warning | `{Sink} dropped {Count} event(s), the oldest, because its queue of {Size} was full: it delivers more slowly than events are raised.` | A sink falls behind (at most once a minute per sink) |

Runs skipped because of a cooldown or a run already in progress are logged at `Debug` level.

The entries of a run of a condition in a [healing group](conditions.md#modules-ingroup) are written in a log scope with
one property, `HealingGroup` (the group's name), so a structured log can filter a module's runs; the message
templates above do not change. Runs of conditions without a group have no such scope.

> [!TIP]
> Alert on every `Error` from `Homeostat.Engine.HealingRunner`, on `Inconclusive` warnings and on approval requests,
> or let the [notifiers](notifications.md) send them for you.

## Traces and metrics

Homeostat uses `System.Diagnostics` directly, with no extra dependencies. The activity source and the
meter are both named `Homeostat` (`HomeostatDiagnostics.Name`).

```csharp
using Homeostat.Diagnostics;

builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource(HomeostatDiagnostics.Name))
    .WithMetrics(m => m.AddMeter(HomeostatDiagnostics.Name));
```

### Activity

Each run produces an activity named `homeostat.heal` with these tags:

| Tag | Example |
|---|---|
| `homeostat.condition` | `weather-feed-down` |
| `homeostat.signal.source` | `weather-feed` |
| `homeostat.instance` | `weather-api-7d9f8` (`HomeostatOptions.InstanceId`) |
| `homeostat.run.id` | `3f2b9c0d...` (`HealingRunResult.RunId`, also on the step events) |
| `homeostat.outcome` | `Healed` |
| `homeostat.group` | `reports` (only for a condition in a [healing group](conditions.md#modules-ingroup)) |

### Metrics

| Instrument | Type | Tags |
|---|---|---|
| `homeostat.healing.runs` | Counter | `condition` |
| `homeostat.healing.actions` | Counter | `condition`, `action`, `dry_run` |
| `homeostat.healing.outcomes` | Counter | `condition`, `outcome` |
| `homeostat.healing.duration` | Histogram (seconds) | `condition`, `outcome` |

Each of these four also carries a `group` tag for a condition in a [healing group](conditions.md#modules-ingroup); the
tag is left out for a condition without a group, so existing queries and series do not change.

Run outcomes: `Healed`, `NotHealed`, `Inconclusive`, `DryRun`, `BudgetExhausted`, `Paused`, `NotApproved`,
`Suppressed`, `ConditionCleared`, `Canceled`, `Failed` (see [Run outcomes](healing-plans.md#run-outcomes)).

Gauges describe the current state, as seen by the instance that reports them:

| Instrument | Type | Tags | Meaning |
|---|---|---|---|
| `homeostat.conditions` | Gauge | `status` (`Inactive`, `Pending`, `Active`) | Conditions by status, on this instance |
| `homeostat.approvals.pending` | Gauge | | Steps waiting for approval on every instance, as last read from the store |
| `homeostat.switches.on` | Gauge | | Application switches and this instance's switches that are on |
| `homeostat.paused` | Gauge (0 or 1) | | 1 while paused (kill switch, timed pause or maintenance window) |
| `homeostat.dry_run` | Gauge (0 or 1) | | 1 while actions are only logged |

### Grafana dashboard

[`deploy/grafana/homeostat-dashboard.json`](https://github.com/engineering87/Homeostat/blob/main/deploy/grafana/homeostat-dashboard.json) is a ready-made dashboard
for Prometheus: active conditions, pending approvals, switches and paused instances; runs per condition, outcomes,
actions executed (and simulated in dry-run), p95 run duration, and outcomes by condition. Import it in Grafana and
choose the Prometheus data source; the `Application` variable filters by the `job` label. It expects the metric names
produced by the OpenTelemetry Prometheus exporter (`homeostat_conditions`, `homeostat_healing_runs_total`,
`homeostat_healing_duration_seconds_bucket`...).

Useful views:

- Success rate per condition: `outcomes{outcome="Healed"}` / `runs`.
- Time to recover: `duration` filtered by `outcome="Healed"`.
- Noisy conditions: `runs` by `condition` over time.

## Runtime state

`IHomeostatControl` exposes the current state:

| Member | Returns |
|---|---|
| `IsPaused`, `PauseReason`, `IsDryRun` | Pause state (kill switch, timed pause, maintenance window) and dry-run; the pause is this instance's view of the [shared control state](persistence-and-clusters.md#shared-control-state) |
| `IsGroupPaused(group)`, `GetGroupPauseReason(group)` | Whether the plans of a [healing group](guardrails.md#pause-per-group) are suspended (global pause, group pause or a window of the group), and why |
| `GetGroups()` | A `HealingGroupStatus` per known group: its conditions, its own pause (`IsPaused`, `PauseReason`, `Pause`) and its limits |
| `GetGroupBudgetAsync(group)` | Actions used and remaining in the group's budget window, from the store; `null` for a group without a budget |
| `GetConditions()` | A `ConditionSnapshot` per condition: status, timestamps, last signal, `ClearingSince`, `SuppressedBy`, `Group` |
| `GetRecentRunsAsync()` | The latest completed runs, newest first, from the store (`RunHistorySize`, default 50); with a shared store, of every instance. Each record carries its `RunId`, the one in observer events, webhooks and the audit log (`null` for runs stored by a development build before 1.0.0-rc.1, which was never published) |
| `GetBudgetAsync()` | Actions used and remaining in the current budget window, from the store |
| `GetConditionHistoryAsync()` | The latest activations and clears, newest first, with the signal that caused them (`ConditionHistorySize`, default 200); from the store when it keeps the history (the built-in stores do; with a shared store, of every instance), merged with this process's events not stored yet; only this process's events when the store cannot be read |
| `GetCoverageAsync(since)` | What was exercised in a period: see [Learning and foresight](intelligence.md#coverage) |

`await IHomeostatApprovals.GetPendingAsync()` lists the steps waiting for approval, oldest first, without expired
requests (from the store, so with a shared store of every instance), and `IHomeostatSwitches.GetActive()` the switches that are on, for the application or for
this instance. `PauseAsync`, `ResumeAsync`, `PauseGroupAsync`, `ResumeGroupAsync` and `ReleaseHoldAsync` change the state: see [Guardrails](guardrails.md#kill-switch)
and [Releasing a hold](healing-plans.md#releasing-a-hold).

The quickest way to see all of it is the status endpoint of [Homeostat.AspNetCore](aspnetcore.md):
`app.MapHomeostatStatus("policy")` maps `GET /homeostat/status`. For `/health`, add Homeostat's own health check with
`AddHealthChecks().AddHomeostatCheck()`.

## Observers: react to events

For the common cases there are built-in observers: the [audit log, the webhook notifier, and the incident and chat
notifiers](notifications.md). For anything else, implement `IHealingObserver`, for example to open an incident in your tracker. Implement
only the methods you need:

```csharp
public sealed class IncidentNotifier(IncidentQueue queue) : IHealingObserver
{
    public void OnRunCompleted(HealingRunResult run)
    {
        if (run.Outcome is HealingRunOutcome.NotHealed or HealingRunOutcome.Inconclusive or HealingRunOutcome.BudgetExhausted)
        {
            queue.Enqueue($"Homeostat could not heal {run.ConditionName}: {run.Outcome}.");   // your code
        }
    }
}
```

```csharp
.AddHomeostat(h => h.AddObserver<IncidentNotifier>())
```

| Method | Called when |
|---|---|
| `OnConditionActivated(ConditionSnapshot)` | A condition becomes active |
| `OnConditionCleared(ConditionSnapshot)` | An active condition clears |
| `OnStepCompleted(HealingStepResult)` | A step finishes: name, success, verification outcome, error |
| `OnRunCompleted(HealingRunResult)` | A run ends: outcome, all steps, start and end time, run id (also on each step) and instance |
| `OnApprovalRequested(PendingApproval)` | A step waits for approval: id, step, expiry |
| `OnApprovalResolved(ApprovalResolution)` | The request was approved, rejected, expired or withdrawn, and by whom |

Condition events are raised on the engine loop and step/run events on the run's thread pool thread, so
an observer can be called concurrently and must be thread-safe. Observers are called in registration
order. `OnStepCompleted` fires only for executed steps (not in dry-run, not for steps skipped by budget or
pause). For a condition in a healing group, the snapshot, the step, the run and the approval request carry it in
`Group`, as does `HomeostatEvent.Group` for sinks (webhooks, audit log); it is `null` otherwise.

`AddObserver<T>()` resolves `T` from the container (registered as a singleton unless you registered it
yourself, in which case keep it a singleton), so the same instance can be injected elsewhere. Registering the same
type twice has no effect.

> [!IMPORTANT]
> Observers are called **synchronously** on Homeostat's threads. Keep them fast and hand off slow work (HTTP calls,
> database writes) to a queue or a background service, or implement `IHomeostatEventSink` instead, which gets its own
> background queue ([Your own sink](notifications.md#your-own-sink)). Exceptions thrown by an observer are logged and
> do not affect healing.

See also: [Notifications and audit](notifications.md), [ASP.NET Core endpoints](aspnetcore.md),
[Persistence and clusters](persistence-and-clusters.md).
