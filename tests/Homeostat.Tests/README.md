# Homeostat.Tests

The unit and scenario tests of every package, in one project. Each folder holds the tests of one area; the namespace is
`Homeostat.Tests` everywhere, so moving a file between folders changes nothing else.

| Folder | What it tests |
|---|---|
| `Engine/` | The healing runner and its parts, one test class per part (`RunAdmission`, `ClusterLeaseKeeper`, `ApprovalGate`, `ActionBudgets`, `StepExecutor`, `SwitchClaims`, `RunRecorder`, `StoreFailureLog`), the shared control state and the lifecycle of its deferred changes (`DeferredStateTests`, FsCheck), coordination, and failure isolation: what Homeostat does when a store, an action or a verifier misbehaves |
| `Conditions/` | Condition rules, trackers, history, seasonality, intelligence, configuration of conditions; property tests (FsCheck) |
| `Groups/` | Healing groups |
| `Signals/` | Detectors, probes, HTTP, metric and health check signals, alert ingestion, presets |
| `Actions/` | Built-in actions |
| `Notifications/` | Notifiers, incidents, Slack interactions, event sinks |
| `Persistence/` | Stores and clusters (Redis tests need a Redis server: see `CONTRIBUTING.md`) |
| `Integrations/` | The integration packages: ASP.NET Core, Azure, caching, data, EF Core, feature flags, gRPC, the health check, Kubernetes, messaging, Polly, the dashboard |
| `Tooling/` | Analyzers, AOT, CLI, documentation checks, public API listing, architecture examples |
| `Support/` | Shared test helpers |

A test for a defect (a regression test) goes in the folder and class of its subject, like any other test.

## Helpers

Prefer these to a new hand-written fake:

| Helper | Use |
|---|---|
| `FaultyStore` | An in-memory store whose operations fail on demand, all calls or after the first n (`store.Fail(nameof(IHomeostatStore.UpdatePlanStateAsync), after: 1)`, `store.FailAll()`), or stop answering until a task completes (`store.Hang(nameof(IHomeostatStore.GetDocumentAsync), release.Task)`, `store.HangAll()`); `SupportsConditionHistory` and `SupportsDocuments` say what it keeps. Counts every call |
| `ScriptedCoordinator` | A coordinator that can be down, refuse the lease, answer late, lose it or fail to release it |
| `TestLogs` | Collects every log entry with its level, category and exception. Add `services.AddLogging(b => b.SetMinimumLevel(LogLevel.Debug))` to see debug entries |
| `HomeostatTestHost.WaitForIdleAsync` | Waits for the runs and store writes started earlier, before arranging the next event |

A part of the runner can also be tested on its own: build it with the real services of a `HomeostatTestHost` (see
`SwitchClaimsTests`).

## Coverage

```bash
dotnet test tests/Homeostat.Tests --settings tests/coverage.runsettings --results-directory TestResults
```

The collector comes with `Microsoft.NET.Test.Sdk`; nothing to install. [`coverage.runsettings`](../coverage.runsettings)
measures the library packages only (not the tests, samples or generated code). The report is a Cobertura XML file under
`TestResults/`. CI runs the tests the same way and uploads the report to
[Codecov](https://codecov.io/gh/engineering87/Homeostat): the Redis tests run there against a real server, so the
coverage of `Homeostat.Redis` is higher than on a machine without one.

## Mutation testing

[Stryker.NET](https://stryker-mutator.io/docs/stryker-net/introduction/) changes the code of the runner's parts one
mutation at a time and checks that a test fails. `stryker-config.json` lists the files it mutates and the test classes
it runs (the whole suite for every mutant would take hours).

Stryker needs its Microsoft Testing Platform runner: its VSTest runner switches mutants on inside the test host, while
xUnit v3 runs the tests in a process of their own, so every mutant would "survive". `HOMEOSTAT_MUTATION_TESTING=true`
builds the tests with the MTP variant of xUnit v3 instead of `xunit.v3.mtp-off`; `dotnet test`, the IDEs and CI never
set it.

```powershell
dotnet tool restore
cd tests/Homeostat.Tests
$env:HOMEOSTAT_MUTATION_TESTING = 'true'; $env:TESTINGPLATFORM_TELEMETRY_OPTOUT = '1'
dotnet stryker
Remove-Item Env:HOMEOSTAT_MUTATION_TESTING
dotnet build -c Release   # back to the VSTest build before running dotnet test
```

The HTML report is written under `StrykerOutput/`. Log calls and string literals are not mutated.

The shared control state (`SharedControl`, `PendingChanges`, `ControlView`, `ControlReads`) has a configuration of its
own, with the tests that exercise it (longer, since they drive the store and its refreshes):
`dotnet stryker --config-file stryker-config.shared-control.json`.

Its score needs reading: about a third of its mutants end in a timeout, which Stryker counts as detected. Most are (a
mutant that never releases the refresh, or never raises a change, blocks the tests), but some time out only because the
machine is busy. At the last run, the eight that changed nothing a wait depends on were checked by hand, one mutation at
a time against the same tests: five change nothing observable (an event handler nobody removes, the order of a list
sorted right after), and the three others are now killed by `SharedControlReadTests`. Stryker's MTP runner
is in preview: check a surprising result before acting on it. Some mutants cannot be killed because they change
nothing observable (for example `a && b` into `a || b` where `b` is always false when `a` is): they stay in the report
as survivors. At the last run, 169 of 183 mutants were killed (92%; all of those of `DeferredState`); of the 14 left,
all but two change nothing observable (the bounds of the cooldown backoff, a message only formatted when debug logging
is on, a claim number that stays distinct, a check the global pause already made). The two that did concern clusters, and now have tests of their own
(`ClusterLeaseKeeperTests.A_lease_that_arrives_after_the_wait_for_it_is_released_at_once` and
`SwitchClaimsTests.The_hold_of_an_application_switch_leaves_alone_a_claim_made_since_without_it`), each checked by
applying its mutation by hand.

## Writing tests that do not fail at random

- Simulated time moves on its own, but slowly on a busy Windows machine (timers fire every 15 ms at best): to reach a
  time far ahead, `host.Time.Advance(...)` instead of waiting.
- Two control changes decided at the same simulated instant are ordered by "doing less wins": advance the time between
  a pause and the resume that follows it.
- After a control change, `await host.WaitForIdleAsync()` before arranging the next event: each change starts a
  read-back of the store in the background.
- A test that measures the memory of the whole process goes in the `MemoryMeasurements` collection, which runs alone.
