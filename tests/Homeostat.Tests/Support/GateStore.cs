using Homeostat.Healing;
using Homeostat.Persistence;

namespace Homeostat.Tests;

/// <summary>An in-memory store (with decision order) with hooks: held unsafe writes, failing answers, documents.</summary>
internal sealed class GateStore : IHomeostatStore
{
    public ValueTask<bool> TryConsumeGroupBudgetAsync(string group, DateTimeOffset now, int limit, TimeSpan window, CancellationToken cancellationToken = default) => Inner.TryConsumeGroupBudgetAsync(group, now, limit, window, cancellationToken);

    public ValueTask<int> GetGroupBudgetUsedAsync(string group, DateTimeOffset now, TimeSpan window, CancellationToken cancellationToken = default) => Inner.GetGroupBudgetUsedAsync(group, now, window, cancellationToken);

    public ValueTask<bool> TrySetGroupPauseAsync(string group, PauseState? pause, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) => Inner.TrySetGroupPauseAsync(group, pause, decidedAt, cancellationToken);

    public InMemoryHomeostatStore Inner { get; } = new();

    public volatile bool HoldUnsafeWrites;

    public volatile bool UnsafeWriteWaiting;

    public volatile bool FailAnswers;

    public ManualResetEventSlim Release { get; } = new(false);

    public TaskCompletionSource UnsafeWriteDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Func<Task>? OnRecentRuns { get; set; }

    public bool Documents { get; init; }

    public Func<Task>? SetDocument { get; init; }

    private int _setDocumentCalls;

    public int SetDocumentCalls => Volatile.Read(ref _setDocumentCalls);

    private async ValueTask<bool> UnsafeAsync(Func<ValueTask<bool>> write)
    {
        if (!HoldUnsafeWrites)
        {
            return await write();
        }

        UnsafeWriteWaiting = true;
        await Task.Run(() => Release.Wait(TimeSpan.FromSeconds(20)), CancellationToken.None);
        try
        {
            return await write();
        }
        finally
        {
            UnsafeWriteDone.TrySetResult();
        }
    }

    public ValueTask<bool> TrySetPauseAsync(PauseState? pause, DateTimeOffset decidedAt, CancellationToken cancellationToken = default)
        => pause is null ? UnsafeAsync(() => Inner.TrySetPauseAsync(null, decidedAt, CancellationToken.None)) : Inner.TrySetPauseAsync(pause, decidedAt, cancellationToken);

    public ValueTask<bool> TrySetSwitchAsync(string name, SwitchState? state, DateTimeOffset decidedAt, CancellationToken cancellationToken = default)
        => state is not null ? UnsafeAsync(() => Inner.TrySetSwitchAsync(name, state, decidedAt, CancellationToken.None)) : Inner.TrySetSwitchAsync(name, state, decidedAt, cancellationToken);

    public ValueTask<bool> TryResolveApprovalAsync(string id, ApprovalStatus status, string? resolvedBy, CancellationToken cancellationToken = default)
        => FailAnswers ? throw new InvalidOperationException("store down") : Inner.TryResolveApprovalAsync(id, status, resolvedBy, cancellationToken);

    public async ValueTask<IReadOnlyList<HealingRunRecord>> GetRecentRunsAsync(int maxRuns, CancellationToken cancellationToken = default)
    {
        if (OnRecentRuns is { } hook)
        {
            await hook();
        }

        return await Inner.GetRecentRunsAsync(maxRuns, cancellationToken);
    }

    public bool SupportsDocuments => Documents;

    public ValueTask<string?> GetDocumentAsync(string key, CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(null);

    public ValueTask SetDocumentAsync(string key, string document, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _setDocumentCalls);
        return SetDocument is { } set ? new ValueTask(set()) : ValueTask.CompletedTask;
    }

    public ValueTask<PlanState> GetPlanStateAsync(string key, CancellationToken cancellationToken = default) => Inner.GetPlanStateAsync(key, cancellationToken);

    public ValueTask<PlanState> UpdatePlanStateAsync(string key, PlanStateUpdate update, CancellationToken cancellationToken = default) => Inner.UpdatePlanStateAsync(key, update, cancellationToken);

    public ValueTask<bool> TryConsumeBudgetAsync(DateTimeOffset now, int limit, TimeSpan window, CancellationToken cancellationToken = default) => Inner.TryConsumeBudgetAsync(now, limit, window, cancellationToken);

    public ValueTask<int> GetBudgetUsedAsync(DateTimeOffset now, TimeSpan window, CancellationToken cancellationToken = default) => Inner.GetBudgetUsedAsync(now, window, cancellationToken);

    public ValueTask AppendRunAsync(HealingRunRecord run, int maxRuns, CancellationToken cancellationToken = default) => Inner.AppendRunAsync(run, maxRuns, cancellationToken);

    public ValueTask<ControlState> GetControlStateAsync(CancellationToken cancellationToken = default) => Inner.GetControlStateAsync(cancellationToken);

    public ValueTask<bool> TryClaimSwitchAsync(SwitchState state, CancellationToken cancellationToken = default) => Inner.TryClaimSwitchAsync(state, cancellationToken);

    public ValueTask<bool> TryReleaseSwitchAsync(string name, string condition, string? instance, DateTimeOffset decidedAt, CancellationToken cancellationToken = default) => Inner.TryReleaseSwitchAsync(name, condition, instance, decidedAt, cancellationToken);

    public ValueTask AddApprovalAsync(ApprovalRecord approval, CancellationToken cancellationToken = default) => Inner.AddApprovalAsync(approval, cancellationToken);

    public ValueTask RemoveApprovalAsync(string id, CancellationToken cancellationToken = default)
        => FailAnswers ? throw new InvalidOperationException("store down") : Inner.RemoveApprovalAsync(id, cancellationToken);
}
