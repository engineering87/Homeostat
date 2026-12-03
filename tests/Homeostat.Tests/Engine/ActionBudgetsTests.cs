using Homeostat.Healing;
using Homeostat.Persistence;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Homeostat.Tests;

/// <summary>The action budgets as a run uses them: fail closed for an action, best effort for a compensation.</summary>
public class ActionBudgetsTests
{
    private const string Condition = "feed-down";
    private const string Source = "feed";

    [Fact]
    public async Task An_action_whose_budget_cannot_be_checked_does_not_run()
    {
        var store = new FaultyStore();
        var logs = new TestLogs();
        var executed = 0;
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.UseStore(_ => store).AddCondition(Condition, c => c.ForSource(Source).Heal(p => p
                .With("renew", _ => { Interlocked.Increment(ref executed); }))),
            services => services.AddSingleton<ILoggerProvider>(logs));
        store.Fail(nameof(IHomeostatStore.TryConsumeBudgetAsync));

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.Failed, run.Outcome);
        Assert.Empty(run.Steps);
        Assert.Equal(0, executed);
        Assert.Contains("Condition feed-down: the store is unavailable; the action budget cannot be checked.", logs.Messages(LogLevel.Error));
    }

    [Fact]
    public async Task A_compensation_runs_even_when_the_store_cannot_count_it()
    {
        var store = new FaultyStore();
        var logs = new TestLogs();
        var undone = 0;
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.UseStore(_ => store).AddCondition(Condition, c => c.ForSource(Source).Heal(p => p
                .With("change", _ => { })
                .UndoWith("revert", (_, _) => { Interlocked.Increment(ref undone); return Task.CompletedTask; })
                .UseVerifier<DistributedTests.NeverHealedVerifier>())),
            services => services
                .AddSingleton<ILoggerProvider>(logs)
                .AddLogging(b => b.SetMinimumLevel(LogLevel.Debug)));

        // The action's own unit is counted; the compensation's is not.
        store.Fail(nameof(IHomeostatStore.TryConsumeBudgetAsync), after: 1);

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.NotHealed, run.Outcome);
        var step = Assert.Single(run.Steps);
        Assert.True(step.UndoSucceeded);
        Assert.Equal(1, undone);
        Assert.Contains("Condition feed-down: the compensating action could not be counted in the budget.", logs.Messages(LogLevel.Debug));
    }

    [Fact]
    public async Task A_compensation_counts_in_the_budget_of_its_group_too()
    {
        var store = new InMemoryHomeostatStore();
        await using var host = await HomeostatTestHost.StartAsync(
            h => h
                .UseStore(_ => store)
                .ConfigureGroup("reports", g => g.MaxActionsPerWindow = 10)
                .AddCondition(Condition, c => c.ForSource(Source).InGroup("reports").Heal(p => p
                    .With("change", _ => { })
                    .UndoWith("revert", (_, _) => Task.CompletedTask)
                    .UseVerifier<DistributedTests.NeverHealedVerifier>())));

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.True(Assert.Single(run.Steps).UndoSucceeded);
        var now = host.Time.GetUtcNow();
        Assert.Equal(2, await store.GetGroupBudgetUsedAsync("reports", now, TimeSpan.FromDays(1)));
        Assert.Equal(2, await store.GetBudgetUsedAsync(now, TimeSpan.FromDays(1)));
    }

    [Fact]
    public async Task A_compensating_action_runs_when_the_budget_is_exhausted()
    {
        var undone = 0;
        await using var host = await HomeostatTestHost.StartAsync(h => h
            .Configure(o => o.MaxActionsPerWindow = 1)
            .AddCondition("feed-down", c => c
                .ForSource("feed")
                .Heal(p => p.With("switch-provider", _ => { }).UndoWith("switch-back", (_, _) => { Interlocked.Increment(ref undone); return Task.CompletedTask; })
                    .UseVerifier<CachingTests.NeverHealed>())));

        // The step used the only unit of the budget: its undo runs all the same.
        host.Publish("feed", SignalSeverity.Unhealthy);
        Assert.True(Assert.Single((await host.WaitForRunAsync("feed-down")).Steps).UndoSucceeded);
        Assert.Equal(1, undone);
    }
}
