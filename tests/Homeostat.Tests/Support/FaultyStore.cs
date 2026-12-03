using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Homeostat.Healing;
using Homeostat.Persistence;

namespace Homeostat.Tests;

/// <summary>
/// An in-memory store whose operations fail or stop answering on demand, one by one:
/// <c>store.Fail(nameof(IHomeostatStore.AppendRunAsync))</c>, <c>store.Hang(nameof(IHomeostatStore.GetDocumentAsync))</c>.
/// Every call is counted, failing or not. For tests of what Homeostat does when the store is down or does not answer;
/// prefer it to a new hand-written store.
/// </summary>
internal sealed class FaultyStore : IHomeostatStore
{
    private readonly IHomeostatStore _inner;
    private readonly ConcurrentDictionary<string, (Func<Exception> Exception, int After)> _failures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _hangs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);

    public FaultyStore(IHomeostatStore? inner = null) => _inner = inner ?? new InMemoryHomeostatStore();

    /// <summary>The store the calls go to when they do not fail.</summary>
    public IHomeostatStore Inner => _inner;

    /// <summary>Whether the store keeps the condition history (by default not: Homeostat keeps it in memory).</summary>
    public bool SupportsConditionHistory { get; init; }

    /// <summary>Whether the store keeps documents such as seasonal baselines (by default not).</summary>
    public bool SupportsDocuments { get; init; }

    /// <summary>
    /// Makes the calls of <paramref name="operation"/> throw (<see cref="InvalidOperationException"/> by default): all of
    /// them, or those after the first <paramref name="after"/> calls counted from now.
    /// </summary>
    public FaultyStore Fail(string operation, Func<Exception>? exception = null, int after = 0)
    {
        _failures[operation] = (exception ?? (() => new InvalidOperationException($"store down ({operation})")), Calls(operation) + after);
        return this;
    }

    /// <summary>Makes every operation fail, as during an outage.</summary>
    public FaultyStore FailAll(Func<Exception>? exception = null) => Fail("*", exception);

    /// <summary>
    /// Makes the calls of <paramref name="operation"/> wait until <paramref name="until"/> completes, or for ever without
    /// it, ignoring their token, as a store that does not answer; then they go on as usual.
    /// </summary>
    public FaultyStore Hang(string operation, Task? until = null)
    {
        _hangs[operation] = until ?? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        return this;
    }

    /// <summary>Makes every operation wait (see <see cref="Hang"/>).</summary>
    public FaultyStore HangAll(Task? until = null) => Hang("*", until);

    /// <summary>
    /// Lets <paramref name="operation"/> (<c>"*"</c>: every operation) work again, failing or hanging no more; without it,
    /// every operation. Calls already waiting go on waiting.
    /// </summary>
    public void Heal(string? operation = null)
    {
        if (operation is null)
        {
            _failures.Clear();
            _hangs.Clear();
        }
        else
        {
            _failures.TryRemove(operation, out _);
            _hangs.TryRemove(operation, out _);
        }
    }

    /// <summary>How many times <paramref name="operation"/> was called, failing or not.</summary>
    public int Calls(string operation) => _calls.TryGetValue(operation, out var count) ? count : 0;

    private Task? Check(string operation)
    {
        var call = _calls.AddOrUpdate(operation, 1, static (_, n) => n + 1);
        if (_failures.TryGetValue("*", out var outage))
        {
            throw outage.Exception();
        }

        if (_failures.TryGetValue(operation, out var failure) && call > failure.After)
        {
            throw failure.Exception();
        }

        return _hangs.TryGetValue("*", out var all) ? all : _hangs.GetValueOrDefault(operation);
    }

    // A call that hangs goes on without its token once released: the caller stopped waiting for it long ago.
    private ValueTask<T> Call<T>(Func<CancellationToken, ValueTask<T>> call, CancellationToken cancellationToken, [CallerMemberName] string operation = "")
    {
        return Check(operation) is { } until ? new ValueTask<T>(AfterAsync(until)) : call(cancellationToken);

        async Task<T> AfterAsync(Task wait)
        {
            await wait.ConfigureAwait(false);
            return await call(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private ValueTask Call(Func<CancellationToken, ValueTask> call, CancellationToken cancellationToken, [CallerMemberName] string operation = "")
    {
        return Check(operation) is { } until ? new ValueTask(AfterAsync(until)) : call(cancellationToken);

        async Task AfterAsync(Task wait)
        {
            await wait.ConfigureAwait(false);
            await call(CancellationToken.None).ConfigureAwait(false);
        }
    }

    public ValueTask<PlanState> GetPlanStateAsync(string key, CancellationToken cancellationToken = default) => Call(ct => _inner.GetPlanStateAsync(key, ct), cancellationToken);

    public ValueTask<PlanState> UpdatePlanStateAsync(string key, PlanStateUpdate update, CancellationToken cancellationToken = default) => Call(ct => _inner.UpdatePlanStateAsync(key, update, ct), cancellationToken);

    public ValueTask<bool> TryConsumeBudgetAsync(DateTimeOffset now, int limit, TimeSpan window, CancellationToken cancellationToken = default) => Call(ct => _inner.TryConsumeBudgetAsync(now, limit, window, ct), cancellationToken);

    public ValueTask<int> GetBudgetUsedAsync(DateTimeOffset now, TimeSpan window, CancellationToken cancellationToken = default) => Call(ct => _inner.GetBudgetUsedAsync(now, window, ct), cancellationToken);

    public ValueTask<bool> TryConsumeGroupBudgetAsync(string group, DateTimeOffset now, int limit, TimeSpan window, CancellationToken cancellationToken = default) => Call(ct => _inner.TryConsumeGroupBudgetAsync(group, now, limit, window, ct), cancellationToken);

    public ValueTask<int> GetGroupBudgetUsedAsync(string group, DateTimeOffset now, TimeSpan window, CancellationToken cancellationToken = default) => Call(ct => _inner.GetGroupBudgetUsedAsync(group, now, window, ct), cancellationToken);

    public ValueTask AppendRunAsync(HealingRunRecord run, int maxRuns, CancellationToken cancellationToken = default) => Call(ct => _inner.AppendRunAsync(run, maxRuns, ct), cancellationToken);

    public ValueTask<IReadOnlyList<HealingRunRecord>> GetRecentRunsAsync(int maxRuns, CancellationToken cancellationToken = default) => Call(ct => _inner.GetRecentRunsAsync(maxRuns, ct), cancellationToken);

    public ValueTask AppendConditionEventAsync(ConditionEventRecord conditionEvent, int maxEvents, CancellationToken cancellationToken = default) => Call(ct => _inner.AppendConditionEventAsync(conditionEvent, maxEvents, ct), cancellationToken);

    public ValueTask<IReadOnlyList<ConditionEventRecord>> GetConditionEventsAsync(int maxEvents, CancellationToken cancellationToken = default) => Call(ct => _inner.GetConditionEventsAsync(maxEvents, ct), cancellationToken);

    public ValueTask<string?> GetDocumentAsync(string key, CancellationToken cancellationToken = default) => Call(ct => _inner.GetDocumentAsync(key, ct), cancellationToken);

    public ValueTask SetDocumentAsync(string key, string document, CancellationToken cancellationToken = default) => Call(ct => _inner.SetDocumentAsync(key, document, ct), cancellationToken);

    /// <summary>Changes what a read of the control state returns, as a store with odd records would (null: as stored).</summary>
    public Func<ControlState, ControlState>? ReadControlState { get; set; }

    public ValueTask<ControlState> GetControlStateAsync(CancellationToken cancellationToken = default)
        => Call(ct => ReadControlState is { } read ? ReadAsync(read, ct) : _inner.GetControlStateAsync(ct), cancellationToken);

    private async ValueTask<ControlState> ReadAsync(Func<ControlState, ControlState> transform, CancellationToken cancellationToken)
        => transform(await _inner.GetControlStateAsync(cancellationToken).ConfigureAwait(false));

    public ValueTask<bool> TrySetPauseAsync(PauseState? pause, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) => Call(ct => _inner.TrySetPauseAsync(pause, decidedAt, ct), cancellationToken);

    public ValueTask<bool> TrySetGroupPauseAsync(string group, PauseState? pause, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) => Call(ct => _inner.TrySetGroupPauseAsync(group, pause, decidedAt, ct), cancellationToken);

    public ValueTask<bool> TrySetSwitchAsync(string name, SwitchState? state, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) => Call(ct => _inner.TrySetSwitchAsync(name, state, decidedAt, ct), cancellationToken);

    public ValueTask<bool> TryClaimSwitchAsync(SwitchState state, CancellationToken cancellationToken = default) => Call(ct => _inner.TryClaimSwitchAsync(state, ct), cancellationToken);

    public ValueTask<bool> TryReleaseSwitchAsync(string name, string condition, string? instance, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) => Call(ct => _inner.TryReleaseSwitchAsync(name, condition, instance, decidedAt, ct), cancellationToken);

    public ValueTask AddApprovalAsync(ApprovalRecord approval, CancellationToken cancellationToken = default) => Call(ct => _inner.AddApprovalAsync(approval, ct), cancellationToken);

    public ValueTask<bool> TryResolveApprovalAsync(string id, ApprovalStatus status, string? resolvedBy, CancellationToken cancellationToken = default) => Call(ct => _inner.TryResolveApprovalAsync(id, status, resolvedBy, ct), cancellationToken);

    public ValueTask RemoveApprovalAsync(string id, CancellationToken cancellationToken = default) => Call(ct => _inner.RemoveApprovalAsync(id, ct), cancellationToken);
}
