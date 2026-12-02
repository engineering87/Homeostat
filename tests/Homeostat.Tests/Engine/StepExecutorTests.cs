using Homeostat.Healing;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Homeostat.Tests;

/// <summary>One step: its action, its verifier and its compensation, and how each of them can fail.</summary>
public class StepExecutorTests
{
    private const string Condition = "feed-down";
    private const string Source = "feed";

    [Fact]
    public async Task A_verifier_that_returns_no_verification_outcome_is_inconclusive()
    {
        var logs = new TestLogs();
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition(Condition, c => c.ForSource(Source).Heal(p => p
                .With("first", _ => { })
                .Then("second", _ => { })
                .UseVerifier<UndefinedOutcomeVerifier>())),
            services => services.AddSingleton<ILoggerProvider>(logs));

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        // Not evidence either way: the run neither stops as healed nor escalates to the second step.
        Assert.Equal(HealingRunOutcome.Inconclusive, run.Outcome);
        var step = Assert.Single(run.Steps);
        Assert.Equal(VerificationOutcome.Inconclusive, step.Verification);
        Assert.Contains(
            "Condition feed-down: the verifier after first returned 42, which is not a VerificationOutcome; treated as Inconclusive.",
            logs.Messages(LogLevel.Error));
    }

    [Fact]
    public async Task A_compensation_that_throws_is_reported_and_the_run_escalates()
    {
        var logs = new TestLogs();
        var second = 0;
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition(Condition, c => c.ForSource(Source).Heal(p => p
                .With("change", _ => { })
                .UndoWith("revert", (_, _) => throw new InvalidOperationException("revert failed"))
                .Then("second", _ => { Interlocked.Increment(ref second); })
                .UseVerifier<DistributedTests.NeverHealedVerifier>())),
            services => services.AddSingleton<ILoggerProvider>(logs));

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.NotHealed, run.Outcome);
        Assert.Collection(
            run.Steps,
            s => Assert.False(s.UndoSucceeded),
            s => Assert.Null(s.UndoSucceeded));
        Assert.Equal(1, second);
        var error = Assert.Single(logs.Entries, e => e.Message == "Condition feed-down: compensating action revert failed.");
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.Equal("revert failed", error.Exception?.Message);
    }

    internal sealed class UndefinedOutcomeVerifier : IHealingVerifier
    {
        public Task<VerificationOutcome> VerifyAsync(HealingContext context, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult((VerificationOutcome)42);
    }
}
