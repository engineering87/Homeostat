using System.Diagnostics;
using Homeostat.Conditions;
using Homeostat.Diagnostics;
using Homeostat.Healing;
using Homeostat.Persistence;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Homeostat.Tests;

/// <summary>
/// Store calls that never answer: given up on after their timeout, not started again while they still run, and never
/// holding the startup or the shutdown.
/// </summary>
public class AbandonedStoreCallTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // ---------------------------------------------------------------- seasonal baselines

    [Fact]
    public async Task A_periodic_baseline_save_that_never_answers_does_not_hold_the_shutdown_and_is_not_started_again()
    {
        var store = new ScriptedStore { Documents = true, SetDocument = (_, _) => new TaskCompletionSource().Task };
        await using var host = await HomeostatTestHost.StartAsync(
            h => h
                .UseStore(_ => store)
                .AddCondition("latency-seasonal", c => c.ForSource("latency").WhenSeasonallyHigh(4, Seasonality.Daily())),
            options: new HomeostatTestHostOptions { AutoAdvanceStep = null });

        for (var i = 0; i < 10; i++)
        {
            host.Signals.TryPublish("latency", SignalSeverity.Healthy, null, 10 + i);
        }

        // The save of the periodic loop (every 5 simulated minutes) starts and hangs.
        var waited = Stopwatch.StartNew();
        while (store.SetDocumentCalls == 0 && waited.Elapsed < TimeSpan.FromSeconds(30))
        {
            host.Time.Advance(SeasonalBaselineKeeper.SaveInterval);
            await Task.Delay(50);
        }

        Assert.Equal(1, store.SetDocumentCalls);

        var keeper = host.Services.GetRequiredService<SeasonalBaselineKeeper>();
        var watch = Stopwatch.StartNew();
        await keeper.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"stopping took {watch.Elapsed}");

        // The final save does not start a second call while the first still runs.
        Assert.Equal(1, store.SetDocumentCalls);
    }

    [Fact]
    public async Task Startup_does_not_wait_for_the_saved_baselines()
    {
        var store = new ScriptedStore { Documents = true, GetDocument = (_, _) => new TaskCompletionSource<string?>().Task };
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddHomeostat(h => h
            .UseStore(_ => store)
            .AddCondition("latency-seasonal", c => c.ForSource("latency").WhenSeasonallyHigh(4, Seasonality.Daily())));
        using var host = builder.Build();

        var watch = Stopwatch.StartNew();
        await host.StartAsync();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"startup took {watch.Elapsed}");

        // The engine waits for the baselines instead, at most StoreWait.
        var keeper = host.Services.GetRequiredService<SeasonalBaselineKeeper>();
        await keeper.Ready.WaitAsync(SeasonalBaselineKeeper.StoreWait + TimeSpan.FromSeconds(10));

        watch.Restart();
        await host.StopAsync();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"shutdown took {watch.Elapsed}");
    }

    [Fact]
    public async Task The_final_baseline_save_ends_with_the_hosts_shutdown_token()
    {
        var store = new GateStore { Documents = true, SetDocument = () => new TaskCompletionSource().Task };
        await using var host = await HomeostatTestHost.StartAsync(
            h => h
                .UseStore(_ => store)
                .AddCondition("latency-seasonal", c => c.ForSource("latency").WhenSeasonallyHigh(4, Seasonality.Daily())),
            options: new HomeostatTestHostOptions { AutoAdvanceStep = null });

        var keeper = host.Services.GetRequiredService<SeasonalBaselineKeeper>();
        await keeper.Ready.WaitAsync(TimeSpan.FromSeconds(20));
        for (var i = 0; i < 10; i++)
        {
            host.Signals.TryPublish("latency", SignalSeverity.Healthy, null, 10 + i);
        }

        var conditions = host.Services.GetRequiredService<ConditionSet>();
        await PollyControlTests.WaitUntilAsync(() => conditions.Trackers.SelectMany(t => t.Definition.Baselines).Any(b => b.Changes > 0));

        // The host's shutdown timeout is over almost at once: the hanging save must not hold the shutdown for StoreWait.
        using var shutdown = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();
        await keeper.StopAsync(shutdown.Token).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"stopping took {watch.Elapsed}");
        Assert.Equal(1, store.SetDocumentCalls);
    }

    // ---------------------------------------------------------------- plan state and condition history

    [Fact]
    public async Task A_plan_state_read_that_never_answers_is_not_started_again_by_each_signal()
    {
        var reads = 0;
        var store = new ScriptedStore
        {
            GetPlanState = (_, _) =>
            {
                Interlocked.Increment(ref reads);
                return new TaskCompletionSource<PlanState>().Task;   // never returns, ignores its token
            },
        };
        await using var host = await HomeostatTestHost.StartAsync(h => h
            .UseStore(_ => store)
            .Configure(o => o.DefaultCooldown = TimeSpan.FromSeconds(1))
            .AddCondition("feed-down", c => c.ForSource("feed").Heal(p => p.With("renew", _ => { }))));

        host.Publish("feed", SignalSeverity.Unhealthy);
        await PollyControlTests.WaitUntilAsync(() => Volatile.Read(ref reads) == 1);

        // Past the read's timeout (10 s, real time): the run gave up, failing closed.
        await Task.Delay(Engine.SharedControl.WriteTimeout + TimeSpan.FromSeconds(1));
        for (var i = 0; i < 5; i++)
        {
            host.Publish("feed", SignalSeverity.Unhealthy);
            await Task.Delay(50);
        }

        await Task.Delay(300);
        Assert.Equal(1, Volatile.Read(ref reads));
        Assert.Empty(host.CompletedRuns);
    }

    [Fact]
    public async Task A_history_read_that_never_answers_is_not_started_again_by_each_request()
    {
        var reads = 0;
        var store = new ScriptedStore
        {
            History = true,
            GetConditionEvents = (_, _) =>
            {
                Interlocked.Increment(ref reads);
                return new TaskCompletionSource<IReadOnlyList<ConditionEventRecord>>().Task;
            },
        };
        var history = new ConditionHistory(store, Options.Create(new HomeostatOptions()), NullLogger<ConditionHistory>.Instance, new FakeTimeProvider(T0));
        history.Record("feed-down", ConditionEventKind.Activated, new Signal("feed", SignalSeverity.Unhealthy, T0), T0);

        using (var first = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await history.ReadAsync(first.Token));
        }

        // The first read still runs: the next request answers at once with this instance's events, without a new read.
        var watch = Stopwatch.StartNew();
        var events = await history.ReadAsync(CancellationToken.None);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"the read took {watch.Elapsed}");
        Assert.Single(events);
        Assert.Equal(1, Volatile.Read(ref reads));
    }

    [Fact]
    public async Task A_history_write_that_never_answers_is_waited_for_again_instead_of_started_again()
    {
        var writes = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ScriptedStore
        {
            History = true,
            AppendConditionEvent = (_, _) =>
            {
                Interlocked.Increment(ref writes);
                return release.Task;   // ignores its token
            },
        };
        var time = new FakeTimeProvider(T0);
        var history = new ConditionHistory(store, Options.Create(new HomeostatOptions()), NullLogger<ConditionHistory>.Instance, time);
        await history.StartAsync(CancellationToken.None);
        history.Record("feed-down", ConditionEventKind.Activated, new Signal("feed", SignalSeverity.Unhealthy, T0), T0);
        await PollyControlTests.WaitUntilAsync(() => Volatile.Read(ref writes) == 1);

        // Past the write's timeout (real time), then past the retry interval (simulated): no second write.
        await Task.Delay(Engine.SharedControl.WriteTimeout + TimeSpan.FromSeconds(1));
        time.Advance(ConditionHistory.RetryInterval + TimeSpan.FromSeconds(1));
        await Task.Delay(300);
        Assert.Equal(1, Volatile.Read(ref writes));

        // Once it ends, the event counts as written: not written a second time.
        release.SetResult();
        time.Advance(ConditionHistory.RetryInterval + TimeSpan.FromSeconds(1));
        await history.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(1, Volatile.Read(ref writes));
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>An in-memory store whose document, plan state and history calls can be replaced.</summary>
    private sealed class ScriptedStore : IHomeostatStore
    {
        public ValueTask<bool> TryConsumeGroupBudgetAsync(string group, DateTimeOffset now, int limit, TimeSpan window, CancellationToken cancellationToken = default) => _inner.TryConsumeGroupBudgetAsync(group, now, limit, window, cancellationToken);

        public ValueTask<int> GetGroupBudgetUsedAsync(string group, DateTimeOffset now, TimeSpan window, CancellationToken cancellationToken = default) => _inner.GetGroupBudgetUsedAsync(group, now, window, cancellationToken);

        public ValueTask<bool> TrySetGroupPauseAsync(string group, PauseState? pause, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) => _inner.TrySetGroupPauseAsync(group, pause, decidedAt, cancellationToken);

        private readonly InMemoryHomeostatStore _inner = new();

        public bool Documents { get; init; }

        public bool History { get; init; }

        public Func<string, CancellationToken, Task<string?>>? GetDocument { get; init; }

        public Func<string, CancellationToken, Task>? SetDocument { get; init; }

        public Func<string, CancellationToken, Task<PlanState>>? GetPlanState { get; init; }

        public Func<ConditionEventRecord, CancellationToken, Task>? AppendConditionEvent { get; init; }

        public Func<int, CancellationToken, Task<IReadOnlyList<ConditionEventRecord>>>? GetConditionEvents { get; init; }

        private int _setDocumentCalls;

        public int SetDocumentCalls => Volatile.Read(ref _setDocumentCalls);

        public bool SupportsDocuments => Documents;

        public bool SupportsConditionHistory => History;

        public ValueTask<string?> GetDocumentAsync(string key, CancellationToken cancellationToken = default)
            => GetDocument is { } get ? new(get(key, cancellationToken)) : new((string?)null);

        public ValueTask SetDocumentAsync(string key, string document, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _setDocumentCalls);
            return SetDocument is { } set ? new(set(key, cancellationToken)) : ValueTask.CompletedTask;
        }

        public ValueTask AppendConditionEventAsync(ConditionEventRecord conditionEvent, int maxEvents, CancellationToken cancellationToken = default)
            => AppendConditionEvent is { } append ? new(append(conditionEvent, cancellationToken)) : ValueTask.CompletedTask;

        public ValueTask<IReadOnlyList<ConditionEventRecord>> GetConditionEventsAsync(int maxEvents, CancellationToken cancellationToken = default)
            => GetConditionEvents is { } get ? new(get(maxEvents, cancellationToken)) : ValueTask.FromResult<IReadOnlyList<ConditionEventRecord>>([]);

        public ValueTask<PlanState> GetPlanStateAsync(string key, CancellationToken cancellationToken = default)
            => GetPlanState is { } get ? new(get(key, cancellationToken)) : _inner.GetPlanStateAsync(key, cancellationToken);

        public ValueTask<PlanState> UpdatePlanStateAsync(string key, PlanStateUpdate update, CancellationToken cancellationToken = default) => _inner.UpdatePlanStateAsync(key, update, cancellationToken);

        public ValueTask<bool> TryConsumeBudgetAsync(DateTimeOffset now, int limit, TimeSpan window, CancellationToken cancellationToken = default) => _inner.TryConsumeBudgetAsync(now, limit, window, cancellationToken);

        public ValueTask<int> GetBudgetUsedAsync(DateTimeOffset now, TimeSpan window, CancellationToken cancellationToken = default) => _inner.GetBudgetUsedAsync(now, window, cancellationToken);

        public ValueTask AppendRunAsync(HealingRunRecord run, int maxRuns, CancellationToken cancellationToken = default) => _inner.AppendRunAsync(run, maxRuns, cancellationToken);

        public ValueTask<IReadOnlyList<HealingRunRecord>> GetRecentRunsAsync(int maxRuns, CancellationToken cancellationToken = default) => _inner.GetRecentRunsAsync(maxRuns, cancellationToken);

        public ValueTask<ControlState> GetControlStateAsync(CancellationToken cancellationToken = default) => _inner.GetControlStateAsync(cancellationToken);

        public ValueTask<bool> TrySetPauseAsync(PauseState? pause, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) => _inner.TrySetPauseAsync(pause, decidedAt, cancellationToken);

        public ValueTask<bool> TrySetSwitchAsync(string name, SwitchState? state, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) => _inner.TrySetSwitchAsync(name, state, decidedAt, cancellationToken);

        public ValueTask<bool> TryClaimSwitchAsync(SwitchState state, CancellationToken cancellationToken = default) => _inner.TryClaimSwitchAsync(state, cancellationToken);

        public ValueTask<bool> TryReleaseSwitchAsync(string name, string condition, string? instance, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) => _inner.TryReleaseSwitchAsync(name, condition, instance, decidedAt, cancellationToken);

        public ValueTask AddApprovalAsync(ApprovalRecord approval, CancellationToken cancellationToken = default) => _inner.AddApprovalAsync(approval, cancellationToken);

        public ValueTask<bool> TryResolveApprovalAsync(string id, ApprovalStatus status, string? resolvedBy, CancellationToken cancellationToken = default) => _inner.TryResolveApprovalAsync(id, status, resolvedBy, cancellationToken);

        public ValueTask RemoveApprovalAsync(string id, CancellationToken cancellationToken = default) => _inner.RemoveApprovalAsync(id, cancellationToken);
    }
}
