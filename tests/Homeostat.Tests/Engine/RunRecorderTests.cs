using Homeostat.Engine;
using Homeostat.Healing;
using Homeostat.Persistence;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Homeostat.Tests;

/// <summary>Recording a run's outcome: the plan state, the history, the observers; and what a store failure does to it.</summary>
public class RunRecorderTests
{
    private const string Condition = "feed-down";
    private const string Source = "feed";

    private int _executed;

    private Task<HomeostatTestHost> StartAsync(FaultyStore store, TestLogs logs)
        => HomeostatTestHost.StartAsync(
            h => h
                .UseStore(_ => store)
                .AddCondition(Condition, c => c.ForSource(Source).Heal(p => p
                    .With("renew", _ => { Interlocked.Increment(ref _executed); })
                    .UseVerifier<EngineTests.AlwaysHealedVerifier>()
                    .Cooldown(TimeSpan.FromHours(1)))),
            services => services
                .AddSingleton<ILoggerProvider>(logs)
                .AddLogging(b => b.SetMinimumLevel(LogLevel.Debug)));

    [Fact]
    public async Task A_history_that_cannot_be_written_is_a_warning_and_the_plan_state_is_still_saved()
    {
        var store = new FaultyStore();
        var logs = new TestLogs();
        await using var host = await StartAsync(store, logs);
        store.Fail(nameof(IHomeostatStore.AppendRunAsync));

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.Healed, run.Outcome);
        Assert.Contains("Condition feed-down: could not record the run in the history.", logs.Messages(LogLevel.Warning));
        Assert.DoesNotContain(logs.Messages(LogLevel.Error), m => m.Contains("could not save the plan state", StringComparison.Ordinal));
        Assert.Empty(await store.Inner.GetRecentRunsAsync(10));
        Assert.True(store.Calls(nameof(IHomeostatStore.UpdatePlanStateAsync)) >= 1);
    }

    [Fact]
    public async Task A_plan_state_that_cannot_be_saved_keeps_the_cooldown_in_memory()
    {
        var store = new FaultyStore();
        var logs = new TestLogs();
        await using var host = await StartAsync(store, logs);
        store.Fail(nameof(IHomeostatStore.UpdatePlanStateAsync));

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.Healed, run.Outcome);
        Assert.Contains("Condition feed-down: could not save the plan state.", logs.Messages(LogLevel.Error));

        // The run is still in the history, and a new triggering signal finds the cooldown without asking the store.
        Assert.Single(await store.Inner.GetRecentRunsAsync(10));
        var reads = store.Calls(nameof(IHomeostatStore.GetPlanStateAsync));
        host.Publish(Source, SignalSeverity.Unhealthy);
        await PollyControlTests.WaitUntilAsync(() => logs.Contains(LogLevel.Debug, "Condition feed-down: not starting, cooldown until"));
        Assert.Equal(1, _executed);
        Assert.Equal(reads, store.Calls(nameof(IHomeostatStore.GetPlanStateAsync)));
    }

    [Fact]
    public async Task A_run_stopped_before_its_first_step_does_not_start_the_cooldown()
    {
        var store = new FaultyStore();
        var logs = new TestLogs();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await HomeostatTestHost.StartAsync(
            h => h
                .UseStore(_ => store)
                .AddCondition(Condition, c => c.ForSource(Source).Heal(p => p
                    .With("renew", _ => { Interlocked.Increment(ref _executed); }).RequireApproval(TimeSpan.FromHours(1)))),
            services => services.AddSingleton<ILoggerProvider>(logs));

        // Paused while the first step waits for its approval: the run ends Paused, with no step and no state written.
        host.Publish(Source, SignalSeverity.Unhealthy);
        var request = await host.WaitForApprovalAsync(Condition);
        var writes = store.Calls(nameof(IHomeostatStore.UpdatePlanStateAsync));
        host.Control.Pause();
        await host.Approvals.ApproveAsync(request.Id, "test");
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.Paused, run.Outcome);
        Assert.Empty(run.Steps);
        Assert.Equal(writes, store.Calls(nameof(IHomeostatStore.UpdatePlanStateAsync)));
        Assert.Single(await store.Inner.GetRecentRunsAsync(10));
    }

    [Fact]
    public async Task Observers_hear_about_each_step_as_it_completes()
    {
        var completed = new List<string>();
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition(Condition, c => c.ForSource(Source).Heal(p => p
                .With("first", _ => { })
                .Then("second", _ => { })
                .UseVerifier<DistributedTests.NeverHealedVerifier>())),
            services => services.AddSingleton<IHealingObserver>(new StepCollector(completed)));

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(["first", "second"], run.Steps.Select(s => s.Name));
        lock (completed)
        {
            Assert.Equal(["first", "second"], completed);
        }
    }

    // ---------------------------------------------------------------- the outcome in the plan state, on the recorder itself

    [Theory]
    [InlineData(HealingRunOutcome.Healed, 0)]
    [InlineData(HealingRunOutcome.NotHealed, 3)]
    [InlineData(HealingRunOutcome.Inconclusive, 3)]
    [InlineData(HealingRunOutcome.Failed, 3)]
    [InlineData(HealingRunOutcome.NotApproved, 2)]
    [InlineData(HealingRunOutcome.BudgetExhausted, 2)]
    [InlineData(HealingRunOutcome.DryRun, 2)]
    [InlineData(HealingRunOutcome.Canceled, 2)]
    public async Task Healed_resets_the_failure_count_a_failure_increments_it_and_the_rest_keep_it(HealingRunOutcome outcome, int failures)
    {
        await using var f = await RecorderFixture.StartAsync(conditionActive: true);
        await f.Store.UpdatePlanStateAsync(f.Key, new PlanStateUpdate { Failures = FailureCountChange.Increment });
        await f.Store.UpdatePlanStateAsync(f.Key, new PlanStateUpdate { Failures = FailureCountChange.Increment });

        Assert.True(await f.SaveAsync(outcome, held: false));

        var state = await f.Store.GetPlanStateAsync(f.Key);
        Assert.Equal(failures, state.ConsecutiveFailures);
        Assert.False(state.Held);
        Assert.NotNull(state.LastRunEndedAt);
    }

    [Fact]
    public async Task A_rejection_holds_the_plan_while_the_condition_stays_active()
    {
        await using var f = await RecorderFixture.StartAsync(conditionActive: true);

        Assert.True(await f.SaveAsync(HealingRunOutcome.NotApproved, held: true));

        Assert.True((await f.Store.GetPlanStateAsync(f.Key)).Held);
    }

    [Theory]
    [InlineData(HealingRunOutcome.NotHealed, false)]
    [InlineData(HealingRunOutcome.NotApproved, true)]
    public async Task A_condition_that_cleared_during_the_run_does_not_keep_its_failure_or_hold(HealingRunOutcome outcome, bool held)
    {
        await using var f = await RecorderFixture.StartAsync(conditionActive: false);

        Assert.True(await f.SaveAsync(outcome, held));

        // The reset written by the clear may have landed before this outcome: it would outlive its episode.
        var state = await f.Store.GetPlanStateAsync(f.Key);
        Assert.Equal(0, state.ConsecutiveFailures);
        Assert.False(state.Held);
        Assert.NotNull(state.LastRunEndedAt);
    }

    private sealed class RecorderFixture : IAsyncDisposable
    {
        public required HomeostatTestHost Host { get; init; }
        public required RunRecorder Recorder { get; init; }
        public required IHomeostatStore Store { get; init; }
        public required HealingRun Run { get; init; }
        public required string Instance { get; init; }

        public string Key => Run.StateKey;

        public static async Task<RecorderFixture> StartAsync(bool conditionActive)
        {
            var host = await HomeostatTestHost.StartAsync(h => h.AddCondition(Condition, c => c.ForSource(Source).Heal(p => p.With("renew", _ => { }))));

            // Paused, so the host's own runner leaves the condition alone while it is active.
            host.Control.Pause();
            var conditions = host.Services.GetRequiredService<Conditions.ConditionSet>();
            var tracker = conditions.Get(Condition)!;
            if (conditionActive)
            {
                host.Publish(Source, SignalSeverity.Unhealthy);
                await host.WaitForConditionAsync(Condition, Conditions.ConditionStatus.Active);
            }
            else
            {
                tracker = new Conditions.ConditionTracker(tracker.Definition);   // never activated
            }

            var options = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<HomeostatOptions>>().Value;
            var store = new InMemoryHomeostatStore();
            var recorder = new RunRecorder(
                store,
                new ObserverNotifier([], Microsoft.Extensions.Logging.Abstractions.NullLogger<ObserverNotifier>.Instance),
                options,
                new PlanStateCache(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            var plan = tracker.Definition.Plan!;
            var run = new HealingRun(
                tracker, plan, new Signal(Source, SignalSeverity.Unhealthy, host.Time.GetUtcNow()),
                $"{options.InstanceId}/{Condition}", group: null, guardrails: null, CancellationToken.None);
            return new RecorderFixture { Host = host, Recorder = recorder, Store = store, Run = run, Instance = options.InstanceId };
        }

        public Task<bool> SaveAsync(HealingRunOutcome outcome, bool held)
        {
            var now = Host.Time.GetUtcNow();
            var result = new HealingRunResult
            {
                RunId = Run.Id,
                ConditionName = Run.Name,
                Instance = Instance,
                Outcome = outcome,
                Steps = [],
                StartedAt = now,
                CompletedAt = now,
            };
            return Recorder.SaveAsync(Run, result, held);
        }

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    private sealed class StepCollector(List<string> completed) : IHealingObserver
    {
        public void OnStepCompleted(HealingStepResult step)
        {
            lock (completed)
            {
                completed.Add(step.Name);
            }
        }
    }
}
