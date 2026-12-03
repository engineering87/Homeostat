using System.Reflection;
using System.Runtime.CompilerServices;
using Homeostat.Guardrails;
using Homeostat.Persistence;
using Homeostat.Testing;

namespace Homeostat.Tests;

public class ActionBudgetTests
{
    [Fact]
    public async Task Refuses_actions_beyond_the_limit_and_recovers_when_the_window_slides()
    {
        var store = new InMemoryHomeostatStore();
        var window = TimeSpan.FromMinutes(10);
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        Assert.True(await store.TryConsumeBudgetAsync(t0, 2, window));
        Assert.True(await store.TryConsumeBudgetAsync(t0.AddMinutes(1), 2, window));
        Assert.False(await store.TryConsumeBudgetAsync(t0.AddMinutes(2), 2, window));
        Assert.Equal(2, await store.GetBudgetUsedAsync(t0.AddMinutes(2), window));

        // The first action leaves the window at minute 10.
        Assert.True(await store.TryConsumeBudgetAsync(t0.AddMinutes(10), 2, window));
        Assert.False(await store.TryConsumeBudgetAsync(t0.AddMinutes(10.5), 2, window));
    }

    [Fact]
    public async Task The_budget_status_is_a_nominal_record_with_required_properties()
    {
        Assert.DoesNotContain(typeof(ActionBudgetStatus).GetConstructors(), c => c.GetParameters().Length > 0);
        Assert.Null(typeof(ActionBudgetStatus).GetMethod("Deconstruct"));
        foreach (var name in new[] { nameof(ActionBudgetStatus.Used), nameof(ActionBudgetStatus.Limit), nameof(ActionBudgetStatus.Window) })
        {
            Assert.NotNull(typeof(ActionBudgetStatus).GetProperty(name)!.GetCustomAttribute<RequiredMemberAttribute>());
        }

        await using var host = await HomeostatTestHost.StartAsync(h => h.Configure(o => o.MaxActionsPerWindow = 7));
        var budget = await host.Control.GetBudgetAsync();
        Assert.Equal(7, budget.Limit);
        Assert.Equal(7, budget.Remaining);
        Assert.False(budget.IsExhausted);
        Assert.Equal(2, new ActionBudgetStatus { Used = 5, Limit = 7, Window = TimeSpan.FromMinutes(1) }.Remaining);
    }
}
