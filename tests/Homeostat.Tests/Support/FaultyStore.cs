using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Homeostat.Healing;
using Homeostat.Persistence;

namespace Homeostat.Tests;

/// <summary>
/// An in-memory store whose operations fail on demand, one by one: <c>store.Fail(nameof(IHomeostatStore.AppendRunAsync))</c>.
/// Every call is counted, failing or not. For tests of what Homeostat does when the store is down; prefer it to a new
/// hand-written store.
/// </summary>
internal sealed class FaultyStore : IHomeostatStore
{
    private readonly IHomeostatStore _inner;
    private readonly ConcurrentDictionary<string, (Func<Exception> Exception, int After)> _failures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);

    public FaultyStore(IHomeostatStore? inner = null) => _inner = inner ?? new InMemoryHomeostatStore();

    /// <summary>The store the calls go to when they do not fail.</summary>
    public IHomeostatStore Inner => _inner;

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
    public FaultyStore FailAll() => Fail("*");

    /// <summary>Lets <paramref name="operation"/> (<c>"*"</c>: the outage) work again; without it, every operation.</summary>
    public void Heal(string? operation = null)
    {
        if (operation is null)
        {
            _failures.Clear();
        }
        else
        {
            _failures.TryRemove(operation, out _);
        }
    }

    /// <summary>How many times <paramref name="operation"/> was called, failing or not.</summary>
    public int Calls(string operation) => _calls.TryGetValue(operation, out var count) ? count : 0;

    private void Check([CallerMemberName] string operation = "")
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
    }

    public ValueTask<PlanState> GetPlanStateAsync(string key, CancellationToken cancellationToken = default) { Check(); return _inner.GetPlanStateAsync(key, cancellationToken); }

    public ValueTask<PlanState> UpdatePlanStateAsync(string key, PlanStateUpdate update, CancellationToken cancellationToken = default) { Check(); return _inner.UpdatePlanStateAsync(key, update, cancellationToken); }

    public ValueTask<bool> TryConsumeBudgetAsync(DateTimeOffset now, int limit, TimeSpan window, CancellationToken cancellationToken = default) { Check(); return _inner.TryConsumeBudgetAsync(now, limit, window, cancellationToken); }

    public ValueTask<int> GetBudgetUsedAsync(DateTimeOffset now, TimeSpan window, CancellationToken cancellationToken = default) { Check(); return _inner.GetBudgetUsedAsync(now, window, cancellationToken); }

    public ValueTask<bool> TryConsumeGroupBudgetAsync(string group, DateTimeOffset now, int limit, TimeSpan window, CancellationToken cancellationToken = default) { Check(); return _inner.TryConsumeGroupBudgetAsync(group, now, limit, window, cancellationToken); }

    public ValueTask<int> GetGroupBudgetUsedAsync(string group, DateTimeOffset now, TimeSpan window, CancellationToken cancellationToken = default) { Check(); return _inner.GetGroupBudgetUsedAsync(group, now, window, cancellationToken); }

    public ValueTask AppendRunAsync(HealingRunRecord run, int maxRuns, CancellationToken cancellationToken = default) { Check(); return _inner.AppendRunAsync(run, maxRuns, cancellationToken); }

    public ValueTask<IReadOnlyList<HealingRunRecord>> GetRecentRunsAsync(int maxRuns, CancellationToken cancellationToken = default) { Check(); return _inner.GetRecentRunsAsync(maxRuns, cancellationToken); }

    public ValueTask AppendConditionEventAsync(ConditionEventRecord conditionEvent, int maxEvents, CancellationToken cancellationToken = default) { Check(); return _inner.AppendConditionEventAsync(conditionEvent, maxEvents, cancellationToken); }

    public ValueTask<IReadOnlyList<ConditionEventRecord>> GetConditionEventsAsync(int maxEvents, CancellationToken cancellationToken = default) { Check(); return _inner.GetConditionEventsAsync(maxEvents, cancellationToken); }

    public ValueTask<string?> GetDocumentAsync(string key, CancellationToken cancellationToken = default) { Check(); return _inner.GetDocumentAsync(key, cancellationToken); }

    public ValueTask SetDocumentAsync(string key, string document, CancellationToken cancellationToken = default) { Check(); return _inner.SetDocumentAsync(key, document, cancellationToken); }

    /// <summary>Changes what a read of the control state returns, as a store with odd records would (null: as stored).</summary>
    public Func<ControlState, ControlState>? ReadControlState { get; set; }

    public ValueTask<ControlState> GetControlStateAsync(CancellationToken cancellationToken = default)
    {
        Check();
        return ReadControlState is { } read ? ReadAsync(read) : _inner.GetControlStateAsync(cancellationToken);

        async ValueTask<ControlState> ReadAsync(Func<ControlState, ControlState> transform)
            => transform(await _inner.GetControlStateAsync(cancellationToken).ConfigureAwait(false));
    }

    public ValueTask<bool> TrySetPauseAsync(PauseState? pause, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) { Check(); return _inner.TrySetPauseAsync(pause, decidedAt, cancellationToken); }

    public ValueTask<bool> TrySetGroupPauseAsync(string group, PauseState? pause, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) { Check(); return _inner.TrySetGroupPauseAsync(group, pause, decidedAt, cancellationToken); }

    public ValueTask<bool> TrySetSwitchAsync(string name, SwitchState? state, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) { Check(); return _inner.TrySetSwitchAsync(name, state, decidedAt, cancellationToken); }

    public ValueTask<bool> TryClaimSwitchAsync(SwitchState state, CancellationToken cancellationToken = default) { Check(); return _inner.TryClaimSwitchAsync(state, cancellationToken); }

    public ValueTask<bool> TryReleaseSwitchAsync(string name, string condition, string? instance, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) { Check(); return _inner.TryReleaseSwitchAsync(name, condition, instance, decidedAt, cancellationToken); }

    public ValueTask AddApprovalAsync(ApprovalRecord approval, CancellationToken cancellationToken = default) { Check(); return _inner.AddApprovalAsync(approval, cancellationToken); }

    public ValueTask<bool> TryResolveApprovalAsync(string id, ApprovalStatus status, string? resolvedBy, CancellationToken cancellationToken = default) { Check(); return _inner.TryResolveApprovalAsync(id, status, resolvedBy, cancellationToken); }

    public ValueTask RemoveApprovalAsync(string id, CancellationToken cancellationToken = default) { Check(); return _inner.RemoveApprovalAsync(id, cancellationToken); }
}
