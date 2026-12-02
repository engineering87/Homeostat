using Homeostat.Healing;
using Homeostat.Persistence;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Homeostat.Tests;

/// <summary>Asking for an approval, and what happens when it cannot be asked.</summary>
public class ApprovalGateTests
{
    private const string Condition = "feed-down";
    private const string Source = "feed";

    [Fact]
    public async Task A_request_the_store_cannot_keep_is_not_approved_and_the_step_does_not_run()
    {
        var store = new FaultyStore();
        var logs = new TestLogs();
        var executed = 0;
        var requested = 0;
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.UseStore(_ => store).AddCondition(Condition, c => c.ForSource(Source).Heal(p => p
                .With("failover", _ => { Interlocked.Increment(ref executed); }).RequireApproval())),
            services => services
                .AddSingleton<IHealingObserver>(new ApprovalCounter(() => Interlocked.Increment(ref requested)))
                .AddSingleton<ILoggerProvider>(logs));
        store.Fail(nameof(IHomeostatStore.AddApprovalAsync));

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        // Nobody could answer a request the store does not have: fail closed, and the plan is not held.
        Assert.Equal(HealingRunOutcome.NotApproved, run.Outcome);
        Assert.Equal(0, executed);
        Assert.Equal(0, requested);
        Assert.Empty(host.Approvals.GetPending());
        Assert.Contains("Condition feed-down: the store is unavailable; the approval cannot be requested.", logs.Messages(LogLevel.Error));
        Assert.DoesNotContain(logs.Messages(LogLevel.Warning), m => m.Contains("plan held", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_rejection_without_a_name_is_logged_as_rejected_by_unknown_and_holds_the_plan()
    {
        var logs = new TestLogs();
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition(Condition, c => c.ForSource(Source).Heal(p => p
                .With("failover", _ => { }).RequireApproval())),
            services => services.AddSingleton<ILoggerProvider>(logs));

        host.Publish(Source, SignalSeverity.Unhealthy);
        var request = await host.WaitForApprovalAsync(Condition);
        Assert.True(host.Approvals.Reject(request.Id));
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.NotApproved, run.Outcome);
        Assert.Contains($"Condition feed-down: approval {request.Id} for failover rejected by unknown.", logs.Messages(LogLevel.Warning));
        Assert.Contains(
            "Condition feed-down: plan held after the rejection; it will run again only after the condition clears.",
            logs.Messages(LogLevel.Warning));
    }

    private sealed class ApprovalCounter(Action onRequested) : IHealingObserver
    {
        public void OnApprovalRequested(PendingApproval request) => onRequested();
    }
}
