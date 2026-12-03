using Homeostat.Healing;
using Homeostat.Persistence;
using Microsoft.Extensions.Logging;

namespace Homeostat.Engine;

/// <summary>
/// The action budgets in the store: the global one (<see cref="HomeostatOptions.MaxActionsPerWindow"/>) and the healing
/// group's (<see cref="HealingGroupOptions.MaxActionsPerWindow"/>).
/// </summary>
internal sealed class ActionBudgets(
    IHomeostatStore store,
    HomeostatOptions options,
    TimeProvider timeProvider,
    ILogger logger,
    StoreFailureLog storeFailures)
{
    // How long a compensating action waits for the store to count it in the budgets: best effort, and a compensation is
    // urgent (it reverts a change that did not help), so shorter than a write that guards a new action.
    private static readonly TimeSpan UndoBudgetWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Consumes the budgets of one action: the group's first (when the group has one), then the global one. <c>null</c>
    /// when the action may run; otherwise how the run ends. A group unit consumed before the global budget refused is not
    /// given back: it costs only the group itself, never another group, and a refund would need a second store write
    /// that could fail in turn.
    /// </summary>
    public async Task<HealingRunOutcome?> ConsumeAsync(HealingRun run, CancellationToken cancellationToken)
    {
        var name = run.Name;
        var guardrails = run.Guardrails;
        var now = timeProvider.GetUtcNow();
        if (guardrails is { MaxActionsPerWindow: { } groupLimit })
        {
            var groupAllowed = await TryConsumeAsync(
                name,
                () => store.TryConsumeGroupBudgetAsync(guardrails.Name, now, groupLimit, guardrails.ActionBudgetWindow, cancellationToken),
                "Condition {Condition}: the store is unavailable; the action budget of its healing group cannot be checked.",
                cancellationToken).ConfigureAwait(false);
            if (groupAllowed is null)
            {
                return HealingRunOutcome.Failed;
            }

            if (groupAllowed == false)
            {
                logger.LogError(
                    "Condition {Condition}: action budget of group '{Group}' exhausted ({Max} actions per {Window}). Manual intervention required.",
                    name, guardrails.Name, groupLimit, guardrails.ActionBudgetWindow);
                return HealingRunOutcome.BudgetExhausted;
            }
        }

        var allowed = await TryConsumeAsync(
            name,
            () => store.TryConsumeBudgetAsync(now, options.MaxActionsPerWindow, options.ActionBudgetWindow, cancellationToken),
            "Condition {Condition}: the store is unavailable; the action budget cannot be checked.",
            cancellationToken).ConfigureAwait(false);
        if (allowed is null)
        {
            return HealingRunOutcome.Failed;
        }

        if (allowed == false)
        {
            logger.LogError(
                "Condition {Condition}: action budget exhausted ({Max} actions per {Window}). Manual intervention required.",
                name, options.MaxActionsPerWindow, options.ActionBudgetWindow);
            return HealingRunOutcome.BudgetExhausted;
        }

        return null;
    }

    /// <summary>
    /// Counts a compensating action in both budgets, best effort: a compensation is never blocked by them, or the
    /// application would stay degraded by a change that did not help. Both at once, so a slow store delays it by one
    /// bound, not two.
    /// </summary>
    public async Task CountCompensationAsync(HealingRun run, CancellationToken cancellationToken)
    {
        var guardrails = run.Guardrails;
        try
        {
            var now = timeProvider.GetUtcNow();
            var counting = new List<Task>(2)
            {
                SharedControl.Bounded(() => store.TryConsumeBudgetAsync(now, options.MaxActionsPerWindow, options.ActionBudgetWindow, cancellationToken), UndoBudgetWait, cancellationToken),
            };
            if (guardrails is { MaxActionsPerWindow: { } groupLimit })
            {
                counting.Add(SharedControl.Bounded(() => store.TryConsumeGroupBudgetAsync(guardrails.Name, now, groupLimit, guardrails.ActionBudgetWindow, cancellationToken), UndoBudgetWait, cancellationToken));
            }

            await Task.WhenAll(counting).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Condition {Condition}: the compensating action could not be counted in the budget.", run.Name);
        }
    }

    /// <summary>
    /// Consumes one unit of a budget in the store: whether the budget allowed it, or <c>null</c> when the store could not
    /// be asked. Fail closed: an action whose budget cannot be checked does not run.
    /// </summary>
    private async Task<bool?> TryConsumeAsync(string name, Func<ValueTask<bool>> consume, string unavailable, CancellationToken cancellationToken)
    {
        try
        {
            return await SharedControl.Bounded(consume, SharedControl.WriteTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            storeFailures.Log(name, ex, unavailable);
            return null;
        }
    }
}
