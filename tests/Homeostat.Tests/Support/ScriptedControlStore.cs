using Homeostat.Healing;
using Homeostat.Persistence;

namespace Homeostat.Tests;

/// <summary>An in-memory store whose control state reads and writes fail on demand, and whose switch writes can be held.</summary>
internal sealed class ScriptedControlStore : IHomeostatStore
{
    public ValueTask<bool> TryConsumeGroupBudgetAsync(string group, DateTimeOffset now, int limit, TimeSpan window, CancellationToken cancellationToken = default) { Check(); return _inner.TryConsumeGroupBudgetAsync(group, now, limit, window, cancellationToken); }

    public ValueTask<int> GetGroupBudgetUsedAsync(string group, DateTimeOffset now, TimeSpan window, CancellationToken cancellationToken = default) { Check(); return _inner.GetGroupBudgetUsedAsync(group, now, window, cancellationToken); }

    public ValueTask<bool> TrySetGroupPauseAsync(string group, PauseState? pause, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) { Check(); return _inner.TrySetGroupPauseAsync(group, pause, decidedAt, cancellationToken); }

    private readonly InMemoryHomeostatStore _inner = new();

    /// <summary>When set, every control state read and write fails with it.</summary>
    public volatile Exception? Fail;

    /// <summary>When set, switch writes wait for it, and record the token they were given.</summary>
    public TaskCompletionSource? HoldSwitchWrites;

    public CancellationToken LastSwitchToken;

    public volatile bool WriteStarted;

    private void Check()
    {
        if (Fail is { } fail)
        {
            throw fail;
        }
    }

    public ValueTask<PlanState> GetPlanStateAsync(string key, CancellationToken cancellationToken = default) => _inner.GetPlanStateAsync(key, cancellationToken);

    /// <summary>Whether <see cref="Fail"/> also applies to plan state updates (the release of a hold).</summary>
    public volatile bool FailPlanState;

    public ValueTask<PlanState> UpdatePlanStateAsync(string key, PlanStateUpdate update, CancellationToken cancellationToken = default)
    {
        if (FailPlanState)
        {
            Check();
        }

        return _inner.UpdatePlanStateAsync(key, update, cancellationToken);
    }

    public ValueTask<bool> TryConsumeBudgetAsync(DateTimeOffset now, int limit, TimeSpan window, CancellationToken cancellationToken = default) => _inner.TryConsumeBudgetAsync(now, limit, window, cancellationToken);

    public ValueTask<int> GetBudgetUsedAsync(DateTimeOffset now, TimeSpan window, CancellationToken cancellationToken = default)
    {
        Check();
        return _inner.GetBudgetUsedAsync(now, window, cancellationToken);
    }

    public ValueTask AppendRunAsync(HealingRunRecord run, int maxRuns, CancellationToken cancellationToken = default) => _inner.AppendRunAsync(run, maxRuns, cancellationToken);

    public ValueTask<IReadOnlyList<HealingRunRecord>> GetRecentRunsAsync(int maxRuns, CancellationToken cancellationToken = default) => _inner.GetRecentRunsAsync(maxRuns, cancellationToken);

    public ValueTask<ControlState> GetControlStateAsync(CancellationToken cancellationToken = default)
    {
        Check();
        return _inner.GetControlStateAsync(cancellationToken);
    }

    public ValueTask<bool> TrySetPauseAsync(PauseState? pause, DateTimeOffset decidedAt, CancellationToken cancellationToken = default)
    {
        Check();
        return _inner.TrySetPauseAsync(pause, decidedAt, cancellationToken);
    }

    public async ValueTask<bool> TrySetSwitchAsync(string name, SwitchState? state, DateTimeOffset decidedAt, CancellationToken cancellationToken = default)
    {
        Check();
        if (HoldSwitchWrites is { } hold)
        {
            LastSwitchToken = cancellationToken;
            WriteStarted = true;
            await hold.Task.ConfigureAwait(false);
        }

        return await _inner.TrySetSwitchAsync(name, state, decidedAt, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<bool> TryClaimSwitchAsync(SwitchState state, CancellationToken cancellationToken = default) => _inner.TryClaimSwitchAsync(state, cancellationToken);

    public ValueTask<bool> TryReleaseSwitchAsync(string name, string condition, string? instance, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) => _inner.TryReleaseSwitchAsync(name, condition, instance, decidedAt, cancellationToken);

    public ValueTask AddApprovalAsync(ApprovalRecord approval, CancellationToken cancellationToken = default) => _inner.AddApprovalAsync(approval, cancellationToken);

    public ValueTask<bool> TryResolveApprovalAsync(string id, ApprovalStatus status, string? resolvedBy, CancellationToken cancellationToken = default)
    {
        Check();
        return _inner.TryResolveApprovalAsync(id, status, resolvedBy, cancellationToken);
    }

    public ValueTask RemoveApprovalAsync(string id, CancellationToken cancellationToken = default) => _inner.RemoveApprovalAsync(id, cancellationToken);
}
