using Homeostat.Conditions;
using Homeostat.Engine;
using Homeostat.Healing;
using Homeostat.Persistence;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Homeostat.Tests;

/// <summary>
/// Whether a plan may run, tested on <see cref="RunAdmission"/> itself: built with the real control and conditions of a
/// host, its own plan state cache, store and clock, so each case sets exactly the state it needs.
/// </summary>
public class RunAdmissionTests
{
    private const string Condition = "feed-down";
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);

    private sealed class Fixture : IAsyncDisposable
    {
        public required HomeostatTestHost Host { get; init; }
        public required RunAdmission Admission { get; init; }
        public required PlanStateCache Cache { get; init; }
        public required FaultyStore Store { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required TestLogs Logs { get; init; }
        public required string InstanceId { get; init; }

        public ConditionDefinition Definition => Host.Services.GetRequiredService<ConditionSet>().Get(Condition)!.Definition;

        public HealingPlan Plan => Definition.Plan!;

        public string Key => Admission.StateKey(Plan);

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    private static async Task<Fixture> StartAsync(bool cluster = false, string? group = null)
    {
        var host = await HomeostatTestHost.StartAsync(h => h.AddCondition(Condition, c =>
        {
            c.ForSource("feed");
            if (group is not null)
            {
                c.InGroup(group);
            }

            c.Heal(p =>
            {
                p.With("renew", _ => { }).Cooldown(Cooldown);
                if (cluster)
                {
                    p.OncePerCluster();
                }
            });
        }));
        var options = host.Services.GetRequiredService<IOptions<HomeostatOptions>>().Value;
        var cache = new PlanStateCache();
        var store = new FaultyStore();
        var time = new FakeTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var logs = new TestLogs();
        var logger = logs.CreateLogger("Homeostat.Engine.HealingRunner");
        var admission = new RunAdmission(
            options, store, host.Control, host.Services.GetRequiredService<ConditionSet>(), cache, time, logger,
            new StoreFailureLog(logger, time));
        return new Fixture { Host = host, Admission = admission, Cache = cache, Store = store, Time = time, Logs = logs, InstanceId = options.InstanceId };
    }

    [Fact]
    public async Task A_cached_hold_is_trusted_for_a_minute_then_read_again_from_the_store()
    {
        await using var f = await StartAsync();
        f.Cache.Known[f.Key] = new PlanState { Held = true };

        // A hold whose read time is unknown is never trusted: the store decides.
        Assert.True(f.Admission.MayStart(f.Definition, f.Plan));

        f.Cache.HeldReadAt[f.Key] = f.Time.GetUtcNow();
        Assert.False(f.Admission.MayStart(f.Definition, f.Plan));
        f.Time.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
        Assert.False(f.Admission.MayStart(f.Definition, f.Plan));

        // Another instance or an operator may have lifted it: from one minute on, the store decides.
        f.Time.Advance(TimeSpan.FromTicks(1));
        Assert.True(f.Admission.MayStart(f.Definition, f.Plan));
    }

    [Fact]
    public async Task The_cooldown_ends_exactly_when_it_has_elapsed()
    {
        await using var f = await StartAsync();
        var ended = f.Time.GetUtcNow() - Cooldown + TimeSpan.FromTicks(1);
        f.Cache.Known[f.Key] = new PlanState { LastRunEndedAt = ended };

        Assert.False(f.Admission.MayStart(f.Definition, f.Plan));
        Assert.Contains($"Condition feed-down: not starting, cooldown until {ended + Cooldown:O}.", f.Logs.Messages(LogLevel.Debug));

        f.Time.Advance(TimeSpan.FromTicks(1));
        Assert.True(f.Admission.MayStart(f.Definition, f.Plan));
    }

    [Fact]
    public async Task A_plan_state_that_cannot_be_read_fails_closed()
    {
        await using var f = await StartAsync();
        f.Store.Fail(nameof(IHomeostatStore.GetPlanStateAsync));

        Assert.False(await f.Admission.ConfirmAsync(f.Plan, f.Key, CancellationToken.None));
        Assert.Contains("Condition feed-down: the store is unavailable; not starting the plan.", f.Logs.Messages(LogLevel.Error));

        f.Store.Heal();
        Assert.True(await f.Admission.ConfirmAsync(f.Plan, f.Key, CancellationToken.None));
    }

    [Fact]
    public async Task A_clear_resets_the_cache_at_once_even_when_the_store_cannot_be_written()
    {
        await using var f = await StartAsync();
        f.Cache.Known[f.Key] = new PlanState { Held = true, ConsecutiveFailures = 3 };
        f.Store.Fail(nameof(IHomeostatStore.UpdatePlanStateAsync));

        var resetting = f.Admission.ResetOnClear(f.Definition)!;
        Assert.False(f.Cache.Known[f.Key].Held);
        Assert.Equal(0, f.Cache.Known[f.Key].ConsecutiveFailures);

        await resetting;
        Assert.Contains("Condition feed-down: could not reset the plan state in the store.", f.Logs.Messages(LogLevel.Error));
        Assert.True(f.Admission.MayStart(f.Definition, f.Plan));
    }

    [Fact]
    public async Task A_clear_resets_an_instance_plan_in_the_store_whoever_ran_it_last()
    {
        await using var f = await StartAsync();
        await f.Store.Inner.UpdatePlanStateAsync(f.Key, new PlanStateUpdate { Held = true, Failures = FailureCountChange.Increment, LastRunBy = "another" });

        await f.Admission.ResetOnClear(f.Definition)!;

        var state = await f.Store.Inner.GetPlanStateAsync(f.Key);
        Assert.False(state.Held);
        Assert.Equal(0, state.ConsecutiveFailures);
        Assert.Equal(state, f.Cache.Known[f.Key]);

        // Once the reset is written, the store is trusted again: a hold written after it (a later rejection) counts.
        await f.Store.Inner.UpdatePlanStateAsync(f.Key, new PlanStateUpdate { Held = true });
        Assert.False(await f.Admission.ConfirmAsync(f.Plan, f.Key, CancellationToken.None));
    }

    [Fact]
    public async Task A_paused_Homeostat_starts_no_plan_and_says_why()
    {
        await using var f = await StartAsync();
        f.Host.Control.Pause();

        Assert.False(f.Admission.MayStart(f.Definition, f.Plan));
        Assert.Contains("Condition feed-down is active, but Homeostat is paused.", f.Logs.Messages(LogLevel.Debug));
    }

    [Fact]
    public async Task A_clear_resets_a_cluster_plan_only_on_the_instance_that_ran_it_last()
    {
        await using var f = await StartAsync(cluster: true);
        Assert.Equal(Condition, f.Key);
        await f.Store.Inner.UpdatePlanStateAsync(f.Key, new PlanStateUpdate { Held = true, Failures = FailureCountChange.Increment, LastRunBy = "another" });

        // One recovered instance must not lift a hold that concerns the whole cluster.
        await f.Admission.ResetOnClear(f.Definition)!;
        Assert.True((await f.Store.Inner.GetPlanStateAsync(f.Key)).Held);

        await f.Store.Inner.UpdatePlanStateAsync(f.Key, new PlanStateUpdate { LastRunBy = f.InstanceId });
        await f.Admission.ResetOnClear(f.Definition)!;
        var state = await f.Store.Inner.GetPlanStateAsync(f.Key);
        Assert.False(state.Held);
        Assert.Equal(0, state.ConsecutiveFailures);
    }

    [Fact]
    public async Task A_run_stops_when_the_group_a_reload_moved_its_condition_to_is_paused()
    {
        await using var f = await StartAsync(group: "reports");
        await f.Host.Control.PauseGroupAsync("reports");
        await f.Host.WaitForIdleAsync();

        // The run started in another group (or in none); the condition is now in "reports", which is paused.
        foreach (var startedIn in new[] { "ingest", null })
        {
            var run = new HealingRun(
                new ConditionTracker(f.Definition), f.Plan, new Signal("feed", SignalSeverity.Unhealthy, f.Time.GetUtcNow()),
                f.Key, startedIn, guardrails: null, CancellationToken.None);
            Assert.Equal(HealingRunOutcome.Paused, f.Admission.StopBeforeStep(run, 0));
        }

        Assert.Contains("Condition feed-down: healing group reports was paused, stopping before step 1.", f.Logs.Messages(LogLevel.Warning));

        // Neither group paused: the run goes on to the next checks (here: the condition is not active).
        // A resume decided at the same instant as the pause loses to it ("doing less wins"): decide it later. And wait for
        // the read-back of the store that each change starts.
        f.Host.Time.Advance(TimeSpan.FromSeconds(1));
        await f.Host.Control.ResumeGroupAsync("reports");
        await f.Host.WaitForIdleAsync();
        var unpaused = new HealingRun(
            new ConditionTracker(f.Definition), f.Plan, new Signal("feed", SignalSeverity.Unhealthy, f.Time.GetUtcNow()),
            f.Key, "ingest", guardrails: null, CancellationToken.None);
        Assert.Equal(HealingRunOutcome.ConditionCleared, f.Admission.StopBeforeStep(unpaused, 0));
    }
}
