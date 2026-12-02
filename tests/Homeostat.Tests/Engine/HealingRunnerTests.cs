using Homeostat.Healing;
using Homeostat.Persistence;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Homeostat.Tests;

/// <summary>The runner's own decisions: the order of the steps and the dry run.</summary>
public class HealingRunnerTests
{
    private const string Condition = "feed-down";
    private const string Source = "feed";

    [Fact]
    public async Task An_adaptive_plan_keeps_the_declared_order_when_the_run_history_is_unavailable()
    {
        var store = new FaultyStore();
        var logs = new TestLogs();
        var order = new List<string>();
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.UseStore(_ => store).AddCondition(Condition, c => c.ForSource(Source).Heal(p => p
                .With("first", _ => { lock (order) { order.Add("first"); } })
                .Then("second", _ => { lock (order) { order.Add("second"); } })
                .UseVerifier<DistributedTests.NeverHealedVerifier>()
                .Adaptive(minimumAttempts: 1))),
            services => services
                .AddSingleton<ILoggerProvider>(logs)
                .AddLogging(b => b.SetMinimumLevel(LogLevel.Debug)));
        store.Fail(nameof(IHomeostatStore.GetRecentRunsAsync));

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.NotHealed, run.Outcome);
        Assert.Equal(["first", "second"], order);
        Assert.Contains("Condition feed-down: run history unavailable; declared step order.", logs.Messages(LogLevel.Debug));
    }

    [Fact]
    public async Task A_dry_run_says_which_steps_would_ask_for_approval()
    {
        var logs = new TestLogs();
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition(Condition, c => c.ForSource(Source).Heal(p => p
                .With("renew", _ => throw new InvalidOperationException("must not run"))
                .Then("failover", _ => throw new InvalidOperationException("must not run")).RequireApproval())),
            services => services.AddSingleton<ILoggerProvider>(logs),
            new HomeostatTestHostOptions { DryRun = true });

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.DryRun, run.Outcome);
        Assert.Empty(run.Steps);
        Assert.Empty(host.Approvals.GetPending());
        var warnings = logs.Messages(LogLevel.Warning);
        Assert.Contains("[dry-run] Condition feed-down: step 1/2 would execute renew.", warnings);
        Assert.Contains("[dry-run] Condition feed-down: step 2/2 would request approval, then execute failover.", warnings);
    }
}
