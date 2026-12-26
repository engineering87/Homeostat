using System.Reflection;
using Homeostat.Conditions;
using Homeostat.Healing;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Homeostat.Tests;

public class EngineTests
{
    private const string Condition = "feed-down";
    private const string Source = "feed";

    private static Task<HomeostatTestHost> StartAsync(Action<HealingPlanBuilder> plan, bool dryRun = false)
        => HomeostatTestHost.StartAsync(
            h => h.AddCondition(Condition, c => c.ForSource(Source).Heal(plan)),
            services => services.AddSingleton<Recorder>(),
            new HomeostatTestHostOptions { DryRun = dryRun });

    [Fact]
    public async Task Runs_the_plan_when_a_condition_activates()
    {
        await using var host = await StartAsync(p => p.With<RecordingAction>().UseVerifier<AlwaysHealedVerifier>());

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.Healed, run.Outcome);
        Assert.Equal(1, host.Services.GetRequiredService<Recorder>().Executions);
        var step = Assert.Single(run.Steps);
        Assert.Equal(nameof(RecordingAction), step.Name);
        Assert.Equal(VerificationOutcome.Healed, step.Verification);
    }

    [Fact]
    public async Task Escalates_when_an_action_throws()
    {
        await using var host = await StartAsync(p => p
            .With<FailingAction>()
            .Then<RecordingAction>()
            .UseVerifier<AlwaysHealedVerifier>());

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.Healed, run.Outcome);
        Assert.Collection(
            run.Steps,
            s => { Assert.False(s.Succeeded); Assert.IsType<InvalidOperationException>(s.Error); Assert.Null(s.Verification); },
            s => { Assert.True(s.Succeeded); Assert.Equal(VerificationOutcome.Healed, s.Verification); });
    }

    [Fact]
    public async Task Escalates_when_verification_says_not_healed()
    {
        await using var host = await StartAsync(p => p
            .With("first", _ => { })
            .Then("second", _ => { })
            .UseVerifier<HealedOnSecondStepVerifier>());

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.Healed, run.Outcome);
        Assert.Equal(
            new VerificationOutcome?[] { VerificationOutcome.NotHealed, VerificationOutcome.Healed },
            run.Steps.Select(s => s.Verification));
    }

    [Fact]
    public async Task Default_verifier_reports_healed_when_the_condition_clears()
    {
        await using var host = await StartAsync(p => p.With("publish-recovery", (context, _) =>
        {
            context.Services.GetRequiredService<ISignalPublisher>().TryPublish(Source, SignalSeverity.Healthy);
            return Task.CompletedTask;
        }));

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.Healed, run.Outcome);
        await host.WaitForConditionAsync(Condition, ConditionStatus.Inactive);
    }

    [Fact]
    public async Task Default_verifier_is_inconclusive_without_new_signals_and_does_not_escalate()
    {
        await using var host = await StartAsync(p => p
            .With("first", _ => { })
            .Then("second", _ => { }));

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.Inconclusive, run.Outcome);
        var step = Assert.Single(run.Steps);
        Assert.Equal("first", step.Name);
    }

    [Fact]
    public async Task Dry_run_executes_nothing()
    {
        await using var host = await StartAsync(p => p.With<RecordingAction>(), dryRun: true);

        host.Publish(Source, SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync(Condition);

        Assert.Equal(HealingRunOutcome.DryRun, run.Outcome);
        Assert.Empty(run.Steps);
        Assert.Equal(0, host.Services.GetRequiredService<Recorder>().Executions);
    }

    [Fact]
    public async Task Paused_host_does_not_start_runs()
    {
        await using var host = await StartAsync(p => p.With<RecordingAction>().UseVerifier<AlwaysHealedVerifier>());
        host.Control.Pause();

        host.Publish(Source, SignalSeverity.Unhealthy);
        await host.WaitForConditionAsync(Condition, ConditionStatus.Active);
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        Assert.Empty(host.CompletedRuns);
        Assert.Equal(0, host.Services.GetRequiredService<Recorder>().Executions);
    }

    // ---------------------------------------------------------------- UseVerifier applies to the whole plan

    [Fact]
    public async Task UseVerifier_replaces_the_verifier_of_every_step_of_the_plan()
    {
        await using var host = await HomeostatTestHost.StartAsync(h => h
            .AddCondition("feed-down", c => c.ForSource("feed")
                .Heal(p => p.With("renew", _ => { }).Then("failover", _ => { }).UseVerifier<NeverHealed>())));

        host.Publish("feed", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("feed-down");

        Assert.Equal(2, run.Steps.Count);
        Assert.All(run.Steps, s => Assert.Equal(VerificationOutcome.NotHealed, s.Verification));
    }

    private sealed class NeverHealed : IHealingVerifier
    {
        public Task<VerificationOutcome> VerifyAsync(HealingContext context, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult(VerificationOutcome.NotHealed);
    }

    // ---------------------------------------------------------------- the default verifier

    [Fact]
    public void The_default_verifier_has_no_public_constructor_and_still_resolves_from_the_services()
    {
        Assert.Empty(typeof(ConditionClearedVerifier).GetConstructors(BindingFlags.Public | BindingFlags.Instance));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHomeostat();
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();

        // Users who decorate it resolve it as a dependency of their own verifier; transient, like before.
        var first = scope.ServiceProvider.GetRequiredService<ConditionClearedVerifier>();
        Assert.NotSame(first, scope.ServiceProvider.GetRequiredService<ConditionClearedVerifier>());
    }

    // ---------------------------------------------------------------- startup

    [Theory]
    [InlineData(true, "Homeostat started in dry-run: actions are logged, not executed. Conditions: 2, with a healing plan: 1.")]
    [InlineData(false, "Homeostat started with dry-run off: actions are executed. Conditions: 2, with a healing plan: 1.")]
    public async Task Says_once_at_startup_that_it_runs_and_in_which_mode(bool dryRun, string expected)
    {
        var logs = new TestLogs();
        await using var host = await HomeostatTestHost.StartAsync(
            h => h
                .AddCondition(Condition, c => c.ForSource(Source).Heal(p => p.With<RecordingAction>()))
                .AddCondition("observed-only", c => c.ForSource("other")),
            services => services.AddSingleton<Recorder>().AddSingleton<ILoggerProvider>(logs),
            new HomeostatTestHostOptions { DryRun = dryRun });

        // The line comes before the first signal is processed: once a condition is active, it has been written.
        host.Publish("other", SignalSeverity.Unhealthy);
        await host.WaitForConditionAsync("observed-only", ConditionStatus.Active);

        Assert.Equal(expected, Assert.Single(logs.Messages(LogLevel.Information), m => m.StartsWith("Homeostat started", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Warns_at_startup_when_no_condition_is_registered()
    {
        var logs = new TestLogs();
        await using var host = await HomeostatTestHost.StartAsync(_ => { }, services => services.AddSingleton<ILoggerProvider>(logs));

        await PollyControlTests.WaitUntilAsync(() => logs.Contains(LogLevel.Warning, "Homeostat started without any registered condition."));

        Assert.DoesNotContain(logs.Messages(LogLevel.Information), m => m.StartsWith("Homeostat started", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- clock skew

    [Fact]
    public async Task A_signal_from_a_clock_ahead_is_processed_as_of_now_and_past_ones_are_kept()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddHomeostat(h => h.AddCondition("feed-down", c => c.ForSource("feed")));
        using var host = builder.Build();
        await host.StartAsync();
        try
        {
            var publisher = host.Services.GetRequiredService<ISignalPublisher>();
            var tracker = host.Services.GetRequiredService<ConditionSet>().Trackers.Single();

            var before = DateTimeOffset.UtcNow;
            publisher.TryPublish(new Signal("feed", SignalSeverity.Unhealthy, before.AddDays(1)));
            await PollyControlTests.WaitUntilAsync(() => tracker.Snapshot().LastSignalAt is not null);
            Assert.InRange(tracker.Snapshot().LastSignalAt!.Value, before, DateTimeOffset.UtcNow);
            Assert.InRange(tracker.Snapshot().ActiveSince!.Value, before, DateTimeOffset.UtcNow);

            // Within the tolerance, or in the past: unchanged.
            var soon = DateTimeOffset.UtcNow.AddSeconds(20);
            publisher.TryPublish(new Signal("feed", SignalSeverity.Unhealthy, soon));
            await PollyControlTests.WaitUntilAsync(() => tracker.Snapshot().LastSignalAt == soon);
            var past = DateTimeOffset.UtcNow.AddHours(-1);
            publisher.TryPublish(new Signal("feed", SignalSeverity.Unhealthy, past));
            await PollyControlTests.WaitUntilAsync(() => tracker.Snapshot().LastSignalAt == past);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    internal sealed class Recorder
    {
        private int _executions;

        public int Executions => Volatile.Read(ref _executions);

        public void Executed() => Interlocked.Increment(ref _executions);
    }

    internal sealed class RecordingAction(Recorder recorder) : IHealingAction
    {
        public Task ExecuteAsync(HealingContext context, CancellationToken cancellationToken)
        {
            recorder.Executed();
            return Task.CompletedTask;
        }
    }

    internal sealed class FailingAction : IHealingAction
    {
        public Task ExecuteAsync(HealingContext context, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Simulated failure.");
    }

    internal sealed class AlwaysHealedVerifier : IHealingVerifier
    {
        public Task<VerificationOutcome> VerifyAsync(HealingContext context, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult(VerificationOutcome.Healed);
    }

    internal sealed class HealedOnSecondStepVerifier : IHealingVerifier
    {
        public Task<VerificationOutcome> VerifyAsync(HealingContext context, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult(context.Step == 0 ? VerificationOutcome.NotHealed : VerificationOutcome.Healed);
    }
}
