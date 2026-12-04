# Rolling out to production

This page is for the team that runs Homeostat in production for the first time. It goes through the stages, from
watching to acting on its own. For each stage it says what to configure, what to measure, and when to move on. It
also says how to take Homeostat out again quickly. Each stage only adds to the one before it. You can stop at any
stage: a Homeostat that only observes is already useful.

| Stage | Configuration | What to measure | Move on when |
|---|---|---|---|
| 1. Observe | Conditions without a plan; dry-run on (the default) | When each condition activates, compared with what the team saw | Every condition activates for the real problems of its kind, and only for those |
| 2. Dry-run plans | Plans added; dry-run still on | What each run would have done, and how often | A person agrees with every decision, and no plan would run too often |
| 3. Act with approval | `DryRun = false`; every step requires approval | Approvals given, rejected and expired; run outcomes | A plan's approvals are routine, and its runs heal |
| 4. Act on its own | Approval removed for one plan at a time | Outcomes, budget use, how often each plan runs | Stays here; a plan that runs every day points to a defect to fix |

## Before you start

- **Know how to stop it.** Map the control endpoints, or install the `homeostat` tool, before anything acts. See
  [Taking Homeostat out](#taking-homeostat-out).
- **Choose a persistent store** when the application runs on several instances, or must remember its decisions
  across restarts. Use `UseFileStore` or `Homeostat.Redis`. Without one, budgets, cooldowns, approvals and history are
  per process. See [Choosing a store](persistence-and-clusters.md#choosing-a-store).
- **Make it visible.** Map the status endpoint (`MapHomeostatStatus`) and the dashboard (`MapHomeostatDashboard`),
  each behind an authorization policy. Then add the audit log (`AddAuditLog`), and send the
  [metrics](observability.md#metrics) to your monitoring. See [ASP.NET Core endpoints](aspnetcore.md) and
  [Notifications and audit](notifications.md).
- **Record the signals** with `AddSignalRecording`. In stages 1 and 2, the recordings let you try a new threshold or a
  new plan against real traffic, without waiting for the next incident. See
  [Recording and replay](intelligence.md#recording-and-replay).
- Read the [security checklist](security.md#checklist).

## 1. Observe

Start with the [starter presets](detectors.md#starter-presets) (`AddWebApiDefaults` or `AddWorkerDefaults`). Add
your own conditions without `Heal(...)`, or without a `Plan` key in configuration. A condition without a plan is
tracked, logged and shown in the status, but never acts. See
[Conditions without a plan](conditions.md#conditions-without-a-plan).

Leave it running long enough to cover the traffic patterns that matter: a full week, so it sees a weekend and the
daily peaks.

**Measure:**

- **Activations of each condition.** Use `homeostat history`, `GET /homeostat/history` or the dashboard. Compare them
  with the alerts and incidents the team handled in the same period.
- **False activations.** These are activations that nobody would call a problem. Tune them with `SustainedFor`,
  `ClearAfter` and thresholds, and check each change against the recordings with `homeostat replay` before you deploy
  it.
- **Missed problems.** These are incidents with no activation. Usually a signal is missing, or the threshold is too
  high.

**Move on when** every condition has activated for each real problem of its kind, and has stayed silent otherwise,
for at least a week.

## 2. Dry-run plans

Give the conditions their [healing plans](healing-plans.md). Dry-run stays on (`DryRun` is `true` by default): each
run logs the steps it would execute and ends with the outcome `DryRun`.

```text
warn: [dry-run] Condition weather-feed-down: step 1/2 would execute RenewFeedClientAction.
```

**Measure:**

- **Whether each decision is right.** For every dry-run run, ask whether a person would have done that first step,
  at that moment. The status, the history and the `homeostat.healing.actions` metric (tag `dry_run`) show them.
- **How often each plan would act.** Run `homeostat replay ./signals --config appsettings.Production.json
  --max-heals 3`. It fails when a plan would have run more often than that over the recorded period.
- **Whether every step can run.** Hold a [game day](integrations.md#validate-plans-with-chaos) in a staging
  environment, with chaos enabled by a switch. Then check which steps never ran with
  `homeostat coverage --last 4h --fail-below 0.8`. See [Coverage](intelligence.md#coverage). Steps that never ran in a
  rehearsal should not run for the first time in production.

**Move on when**:

- the team agrees with the decisions;
- the replay stays within the number of runs you consider normal;
- the game day has exercised the steps you are about to enable.

## 3. Act with approval

Set `DryRun = false` (in `Homeostat:Options`, see [Global options](configuration.md#global-options)). The option is
read at startup. Before you do, make every step require approval, with `.RequireApproval()` after the step or
`"RequireApproval": true` in configuration. The Kubernetes and Azure actions already require approval by default.

Dry-run is global: from now on, every condition with a plan acts. Keep conditions whose plans did not pass stage 2
without a plan.

Approve from the dashboard, the `homeostat` tool, Slack or Microsoft Teams. See
[Human in the loop](healing-plans.md#human-in-the-loop-requireapproval). Keep the [action budget](guardrails.md#action-budget)
small at first: `MaxActionsPerWindow` bounds the worst case.

**Measure:**

- **Approvals given, rejected and expired.** A rejected approval stops the run with `NotApproved` and holds the plan.
  Each rejection says which step was wrong.
- **[Run outcomes](healing-plans.md#run-outcomes):** `Healed`, `NotHealed`, `Inconclusive`. A step that is approved
  but does not heal needs a better step or a better verifier.
- **The time a person takes to approve.** This is what acting on its own will save.

**Move on, one plan at a time, when** the plan's approvals have become routine: approved every time, with `Healed`
outcomes, over several incidents.

## 4. Act on its own

Remove the approval from one plan at a time. Start with steps that are cheap to undo and stay inside the process,
such as switches, a renewed client or a cache purge. Keep approvals on steps that change infrastructure or what users
see; the [security guide](security.md#rollout-and-blast-radius) recommends it.

**Keep watching:**

- **Outcomes per plan.** A plan whose `NotHealed` outcomes grow has stopped matching the problem.
- **Budget and cooldown.** An exhausted budget (`BudgetExhausted`) means something acts far more often than
  expected.
- **How often each plan runs.** A plan that runs every day is a defect to fix, not a success. The history and the
  audit log show where to look.

## Taking Homeostat out

From the quickest to the most permanent:

| Need | How | Effect |
|---|---|---|
| Stop all actions now | `homeostat pause --for 2h`, `POST /homeostat/pause`, the dashboard, or `IHomeostatControl.PauseAsync` | No new run starts, and a run in progress stops before its next step. Conditions are still tracked. With a shared store, every instance stops within `ControlRefreshInterval` (5 seconds by default). See [Kill switch](guardrails.md#kill-switch) |
| Stop one module | `homeostat pause --group reports` | Only that [healing group](guardrails.md#healing-groups) stops |
| Stop during known risky periods | `AddMaintenanceWindow` | Homeostat behaves as paused during the window. See [Maintenance windows](guardrails.md#maintenance-windows) |
| Stop one plan | Remove its `Plan` key in configuration, or its `Heal(...)` in code | From configuration the change applies while the application runs. See [Changes at runtime](configuration.md#changes-at-runtime) |
| Go back to observing | `DryRun = true` | Applies at the next start |
| Remove it | Remove `AddHomeostat` | The application runs as before. Homeostat changes nothing outside its own actions |

A pause does not undo what has already been done. A switch that Homeostat turned on is turned off when its condition
clears (`TurnOffWhenCleared`, the default), or by hand with `homeostat switch off <name>`. Changes on the platform,
such as a scaled or rolled-back deployment or a disabled Front Door origin, stay until someone reverts them.

## Tell us how it went

Homeostat is a release candidate. Reports from real use decide what changes before 1.0: what activated when it
should not have, what a plan did that you did not expect, which defaults you had to change. Open a
[field report](https://github.com/engineering87/Homeostat/issues/new?template=field-report.yml). It asks for the
stage you reached, the conditions and plans you used, and the numbers above. Leave out host names, credentials and
anything else internal.

See also: [Getting started](getting-started.md) · [Guardrails](guardrails.md) · [Security](security.md) ·
[Learning and foresight](intelligence.md) · [Tools](tools.md)
