using System.Collections.Concurrent;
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

    // ---------------------------------------------------------------- compensation after an action that timed out or was abandoned

    [Fact]
    public async Task A_compensating_action_runs_after_an_action_that_timed_out_but_not_after_one_that_refused()
    {
        var undone = 0;
        await using var host = await HomeostatTestHost.StartAsync(h => h
            .AddCondition("origin-down", c => c
                .ForSource("origin")
                .Heal(p => p.With("disable-origin", (_, ct) => Task.Delay(Timeout.Infinite, ct)).ActionTimeout(TimeSpan.FromSeconds(5))
                    .UndoWith("enable-origin", (_, _) => { Interlocked.Increment(ref undone); return Task.CompletedTask; })))
            .AddCondition("cache-down", c => c
                .ForSource("cache")
                .Heal(p => p.With("purge", (_, _) => throw new InvalidOperationException("already purged by someone"))
                    .UndoWith("restore", (_, _) => { Interlocked.Increment(ref undone); return Task.CompletedTask; }))));

        host.Publish("origin", SignalSeverity.Unhealthy);
        var step = Assert.Single((await host.WaitForRunAsync("origin-down")).Steps);
        Assert.False(step.Succeeded);
        Assert.True(step.UndoSucceeded);
        Assert.Equal(1, undone);

        host.Publish("cache", SignalSeverity.Unhealthy);
        Assert.Null(Assert.Single((await host.WaitForRunAsync("cache-down")).Steps).UndoSucceeded);
        Assert.Equal(1, undone);
    }

    [Fact]
    public async Task The_compensation_of_an_abandoned_action_runs_once_the_action_has_ended()
    {
        var order = new ConcurrentQueue<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition("feed-down", c => c.ForSource("feed").Heal(p => p
                .With("switch-to-backup", async (_, _) =>
                {
                    started.TrySetResult();
                    await release.Task;   // ignores its token
                    order.Enqueue("action ended");
                })
                .ActionTimeout(TimeSpan.FromMinutes(1))
                .UndoWith("switch-to-primary", (_, _) =>
                {
                    order.Enqueue("undo");
                    return Task.CompletedTask;
                }))),
            options: new HomeostatTestHostOptions { AutoAdvanceStep = null });

        host.Publish("feed", SignalSeverity.Unhealthy);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        host.Time.Advance(TimeSpan.FromMinutes(1));   // the action times out, and is abandoned a moment later

        await Task.Delay(1000);
        Assert.Empty(order);   // not compensated while the action may still apply its change

        release.SetResult();
        var run = await host.WaitForRunAsync("feed-down");
        Assert.Equal(["action ended", "undo"], order.ToArray());
        var step = Assert.Single(run.Steps);
        Assert.IsType<TimeoutException>(step.Error);
        Assert.True(step.UndoSucceeded);
    }

    [Fact]
    public async Task The_compensation_of_an_action_that_never_ends_is_not_run_and_the_run_ends()
    {
        var undos = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition("feed-down", c => c.ForSource("feed").Heal(p => p
                .With("switch-to-backup", (_, _) =>
                {
                    started.TrySetResult();
                    return new TaskCompletionSource().Task;   // never ends, ignores its token
                })
                .ActionTimeout(TimeSpan.FromMinutes(1))
                .UndoWith("switch-to-primary", (_, _) =>
                {
                    Interlocked.Increment(ref undos);
                    return Task.CompletedTask;
                }))),
            options: new HomeostatTestHostOptions { AutoAdvanceStep = null });

        host.Publish("feed", SignalSeverity.Unhealthy);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The action's timeout, then the wait for it to end (bounded by the compensation's timeout).
        var running = host.WaitForRunAsync("feed-down", TimeSpan.FromSeconds(20));
        while (!running.IsCompleted)
        {
            host.Time.Advance(TimeSpan.FromMinutes(1));
            await Task.WhenAny(running, Task.Delay(200));
        }

        var step = Assert.Single((await running).Steps);
        Assert.IsType<TimeoutException>(step.Error);
        Assert.False(step.UndoSucceeded);
        Assert.Equal(0, Volatile.Read(ref undos));
    }

    [Fact]
    public async Task A_run_whose_undo_is_refused_because_the_action_still_runs_does_not_escalate()
    {
        var next = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await HomeostatTestHost.StartAsync(
            h => h
                .Configure(o => o.DryRun = false)
                .AddCondition("feed-down", c => c.ForSource("feed").Heal(p => p
                    .With("switch-to-backup", (_, _) =>
                    {
                        started.TrySetResult();
                        return new TaskCompletionSource().Task;   // never ends, ignores its token
                    })
                    .ActionTimeout(TimeSpan.FromMinutes(1))
                    .UndoWith("switch-to-primary", (_, _) => Task.CompletedTask)
                    .Then("restart-feed", (_, _) =>
                    {
                        Interlocked.Increment(ref next);
                        return Task.CompletedTask;
                    }))),
            options: new HomeostatTestHostOptions { AutoAdvanceStep = null });

        host.Publish("feed", SignalSeverity.Unhealthy);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var running = host.WaitForRunAsync("feed-down", TimeSpan.FromSeconds(20));
        while (!running.IsCompleted)
        {
            host.Time.Advance(TimeSpan.FromMinutes(1));
            await Task.WhenAny(running, Task.Delay(200));
        }

        var run = await running;
        Assert.Equal(HealingRunOutcome.Failed, run.Outcome);
        var step = Assert.Single(run.Steps);
        Assert.False(step.UndoSucceeded);
        Assert.Equal(0, Volatile.Read(ref next));
    }

    // ---------------------------------------------------------------- verifier and step scope

    [Fact]
    public async Task A_verifier_whose_constructor_throws_makes_the_step_inconclusive_and_keeps_its_result()
    {
        await using var host = await HomeostatTestHost.StartAsync(h => h
            .AddCondition("feed-down", c => c.ForSource("feed").Heal(p => p.With("renew", _ => { }).UseVerifier<UnbuildableVerifier>())));

        host.Publish("feed", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("feed-down");

        Assert.Equal(HealingRunOutcome.Inconclusive, run.Outcome);
        var step = Assert.Single(run.Steps);
        Assert.True(step.Succeeded);
        Assert.Equal(VerificationOutcome.Inconclusive, step.Verification);
        Assert.NotNull(step.Error);
    }

    internal sealed class UnbuildableVerifier : IHealingVerifier
    {
        public UnbuildableVerifier() => throw new InvalidOperationException("The probe client is not configured.");

        public Task<VerificationOutcome> VerifyAsync(HealingContext context, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult(VerificationOutcome.Healed);
    }

    [Fact]
    public async Task A_step_service_that_fails_to_dispose_does_not_turn_a_healed_run_into_a_failed_one()
    {
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition("feed-down", c => c.ForSource("feed").Heal(p => p
                .With("renew", sp => sp.GetRequiredService<FailingDisposal>())
                .UseVerifier<HealedVerifier>())),
            services => services.AddScoped<FailingDisposal>());

        host.Publish("feed", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("feed-down");

        Assert.Equal(HealingRunOutcome.Healed, run.Outcome);
        Assert.Single(run.Steps);
    }

    internal sealed class FailingDisposal : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => throw new InvalidOperationException("The client could not flush its buffer.");
    }

    internal sealed class HealedVerifier : IHealingVerifier
    {
        public Task<VerificationOutcome> VerifyAsync(HealingContext context, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult(VerificationOutcome.Healed);
    }

    internal sealed class UndefinedOutcomeVerifier : IHealingVerifier
    {
        public Task<VerificationOutcome> VerifyAsync(HealingContext context, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult((VerificationOutcome)42);
    }
}
