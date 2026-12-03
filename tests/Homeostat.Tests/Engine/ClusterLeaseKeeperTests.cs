using Homeostat.Healing;
using Homeostat.Persistence;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Homeostat.Tests;

/// <summary>The cluster lease of a <c>OncePerCluster</c> plan: acquired before the run, released or kept after it.</summary>
public class ClusterLeaseKeeperTests
{
    private const string Condition = "feed-down";
    private const string Source = "feed";

    // Every part of the runner logs in the runner's documented category.
    private const string Runner = "Homeostat.Engine.HealingRunner";

    private int _executed;

    private Task<HomeostatTestHost> StartAsync(ScriptedCoordinator coordinator, TestLogs logs, IHomeostatStore? store = null, TimeSpan? cooldown = null)
        => HomeostatTestHost.StartAsync(
            h =>
            {
                h.UseCoordinator(_ => coordinator);
                if (store is not null)
                {
                    h.UseStore(_ => store);
                }

                h.AddCondition(Condition, c => c.ForSource(Source).Heal(p => p
                    .With("renew", _ => { Interlocked.Increment(ref _executed); })
                    .UseVerifier<EngineTests.AlwaysHealedVerifier>()
                    .Cooldown(cooldown ?? TimeSpan.FromMinutes(5))
                    .OncePerCluster()));
            },
            services => services
                .AddSingleton<ILoggerProvider>(logs)
                .AddLogging(b => b.SetMinimumLevel(LogLevel.Debug)));

    [Fact]
    public async Task A_coordinator_that_is_down_fails_closed_and_logs_one_error_a_minute()
    {
        const string Unavailable = "Condition feed-down: the coordinator is unavailable; not starting the cluster plan.";
        var coordinator = new ScriptedCoordinator { Down = true };
        var logs = new TestLogs();
        await using var host = await StartAsync(coordinator, logs);

        // One signal at a time: a signal that arrives while the previous start is in flight is not a new attempt.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            host.Publish(Source, SignalSeverity.Unhealthy);
            var expected = attempt;
            await PollyControlTests.WaitUntilAsync(() => logs.Entries.Count(e => e.Message == Unavailable) == expected);
        }

        Assert.Single(logs.Messages(LogLevel.Error), m => m == Unavailable);
        Assert.Equal(2, logs.Messages(LogLevel.Debug).Count(m => m == Unavailable));
        Assert.Equal(0, _executed);
        Assert.Empty(host.CompletedRuns);
    }

    [Fact]
    public async Task A_plan_held_by_another_instance_does_not_run_here()
    {
        var coordinator = new ScriptedCoordinator { HeldElsewhere = true };
        var logs = new TestLogs();
        await using var host = await StartAsync(coordinator, logs);

        host.Publish(Source, SignalSeverity.Unhealthy);
        await PollyControlTests.WaitUntilAsync(() => logs.Contains(LogLevel.Debug, "Condition feed-down: the plan is running on another instance."));
        await host.WaitForIdleAsync();

        Assert.Equal(0, _executed);
        Assert.Empty(host.CompletedRuns);
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Warning && e.Category == Runner);
    }

    [Fact]
    public async Task The_lease_is_released_after_the_run()
    {
        var coordinator = new ScriptedCoordinator();
        await using var host = await StartAsync(coordinator, new TestLogs());

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);
        await host.WaitForIdleAsync();

        Assert.Equal(HealingRunOutcome.Healed, run.Outcome);
        Assert.Equal(1, coordinator.Acquired);
        Assert.Equal(1, coordinator.Released);
    }

    [Fact]
    public async Task A_lease_that_cannot_be_released_is_a_warning_and_the_run_keeps_its_outcome()
    {
        var coordinator = new ScriptedCoordinator { ReleaseFails = true };
        var logs = new TestLogs();
        await using var host = await StartAsync(coordinator, logs);

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);
        await host.WaitForIdleAsync();

        Assert.Equal(HealingRunOutcome.Healed, run.Outcome);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Category == Runner
            && e.Message == "Condition feed-down: could not release the cluster lease; it will expire.");
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task A_lease_that_arrives_after_the_wait_for_it_is_released_at_once()
    {
        const string Unavailable = "Condition feed-down: the coordinator is unavailable; not starting the cluster plan.";
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new ScriptedCoordinator { Answer = answer.Task };
        var logs = new TestLogs();
        await using var host = await StartAsync(coordinator, logs);

        // The request hangs past its timeout (10 s, real time): the plan does not start, failing closed.
        host.Publish(Source, SignalSeverity.Unhealthy);
        await Task.Delay(Engine.SharedControl.WriteTimeout);
        await PollyControlTests.WaitUntilAsync(() => logs.Contains(LogLevel.Error, Unavailable));

        // The lease is granted afterwards: kept, its renewal would keep every other instance from running the plan.
        answer.SetResult();
        await PollyControlTests.WaitUntilAsync(() => coordinator.Released == 1);
        Assert.Equal(1, coordinator.Acquired);
        Assert.Equal(0, _executed);
        Assert.Empty(host.CompletedRuns);
    }

    [Fact]
    public async Task When_the_plan_state_cannot_be_saved_the_lease_is_kept_for_the_cooldown()
    {
        var coordinator = new ScriptedCoordinator();
        var store = new FaultyStore();
        var logs = new TestLogs();
        await using var host = await StartAsync(coordinator, logs, store, cooldown: TimeSpan.FromMinutes(10));
        store.Fail(nameof(IHomeostatStore.UpdatePlanStateAsync));

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);
        await host.WaitForIdleAsync();

        // The cooldown exists only here: the lease keeps the other instances from running the plan meanwhile.
        Assert.Equal(HealingRunOutcome.Healed, run.Outcome);
        Assert.Contains("Condition feed-down: could not save the plan state.", logs.Messages(LogLevel.Error));
        Assert.Contains(logs.Messages(LogLevel.Warning), m => m.StartsWith("Condition feed-down: the plan state was not saved; keeping the cluster lease for the cooldown", StringComparison.Ordinal));
        Assert.Equal(0, coordinator.Released);

        // And this instance keeps the cooldown in memory: a new triggering signal does not run the plan again.
        host.Publish(Source, SignalSeverity.Unhealthy);
        await PollyControlTests.WaitUntilAsync(() => logs.Contains(LogLevel.Debug, "Condition feed-down: not starting, cooldown until"));
        Assert.Equal(1, _executed);

        // Ten simulated minutes later, the lease is released. Advanced by hand: automatic advancing would take 600 ticks,
        // more than the wait on a busy Windows machine, whose timers fire every 15 ms at best.
        host.Time.Advance(TimeSpan.FromMinutes(10));
        await PollyControlTests.WaitUntilAsync(() => coordinator.Released == 1);
        Assert.Single(host.CompletedRuns);
    }
}
