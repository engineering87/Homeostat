using Homeostat.Conditions;
using Homeostat.Engine;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Homeostat.Tests;

/// <summary>
/// The claims on the switches steps turn on, tested on the component itself: built with the real switches of a host, and
/// a run whose condition is in the state each case needs.
/// </summary>
public class SwitchClaimsTests
{
    private const string Condition = "feed-down";
    private const string Switch = "read-only";

    private static async Task<(HomeostatTestHost Host, SwitchClaims Claims, HomeostatSwitches Switches, SwitchOwnership Ownership, HealingRun Run)> StartAsync(TestLogs logs)
    {
        var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition(Condition, c => c.ForSource("feed").Heal(p => p.TurnOnSwitch(Switch))),
            services => services.AddSingleton<ILoggerProvider>(logs));
        var switches = host.Services.GetRequiredService<HomeostatSwitches>();
        var ownership = host.Services.GetRequiredService<SwitchOwnership>();
        var claims = new SwitchClaims(switches, ownership, host.Time, logs.CreateLogger("test"));

        // A tracker of its own, never activated: the condition is not active, as if it cleared while the step ran.
        var definition = host.Services.GetRequiredService<ConditionSet>().Get(Condition)!.Definition;
        var run = new HealingRun(
            new ConditionTracker(definition), definition.Plan!, new Signal("feed", SignalSeverity.Unhealthy, host.Time.GetUtcNow()),
            "test/" + Condition, group: null, guardrails: null, CancellationToken.None);
        return (host, claims, switches, ownership, run);
    }

    [Fact]
    public async Task A_switch_turned_on_by_a_step_whose_condition_cleared_meanwhile_is_turned_off_at_once()
    {
        var logs = new TestLogs();
        var (host, claims, switches, ownership, run) = await StartAsync(logs);
        await using var owned = host;
        var step = run.Plan.Steps[0];

        var byHand = claims.TurnedOnByHand(run, step);
        await switches.TurnOnLocal(Switch);   // what the step's action does
        await claims.ClaimAsync(run, step, byHand);

        // Nobody else would turn it off: the engine released the condition's switches before this one was claimed.
        Assert.False(byHand);
        Assert.False(switches.IsOn(Switch));
        Assert.False(ownership.IsOwned(Switch));
        Assert.Contains(
            "Condition feed-down cleared while step Turn on switch 'read-only' ran: switch read-only turned off.",
            logs.Messages(LogLevel.Information));
    }

    [Fact]
    public async Task A_switch_a_person_turned_on_is_never_claimed()
    {
        var logs = new TestLogs();
        var (host, claims, switches, ownership, run) = await StartAsync(logs);
        await using var owned = host;
        var step = run.Plan.Steps[0];

        await switches.TurnOnLocal(Switch);   // by hand, before the step
        var byHand = claims.TurnedOnByHand(run, step);
        await claims.ClaimAsync(run, step, byHand);

        // The condition is not active, yet the switch stays on: it is the person's decision, not the condition's.
        Assert.True(byHand);
        Assert.True(switches.IsOn(Switch));
        Assert.False(ownership.IsOwned(Switch));
    }

    [Fact]
    public async Task An_application_switch_of_a_cluster_plan_whose_condition_cleared_meanwhile_is_turned_off_at_once()
    {
        var logs = new TestLogs();
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition(Condition, c => c.ForSource("feed").Heal(p => p.TurnOnSwitch(Switch).OncePerCluster())),
            services => services.AddSingleton<ILoggerProvider>(logs));
        var switches = host.Services.GetRequiredService<HomeostatSwitches>();
        var claims = new SwitchClaims(switches, host.Services.GetRequiredService<SwitchOwnership>(), host.Time, logs.CreateLogger("test"));
        var definition = host.Services.GetRequiredService<ConditionSet>().Get(Condition)!.Definition;
        var run = new HealingRun(
            new ConditionTracker(definition), definition.Plan!, new Signal("feed", SignalSeverity.Unhealthy, host.Time.GetUtcNow()),
            Condition, group: null, guardrails: null, CancellationToken.None);
        var step = run.Plan.Steps[0];

        Assert.True(run.IsCluster);
        Assert.False(claims.TurnedOnByHand(run, step));   // never for a cluster plan: the store records the owner
        await switches.TurnOnForConditionAsync(Switch, Condition, CancellationToken.None);   // what the step's action does
        Assert.Equal(Condition, switches.GetShared(Switch)?.Condition);
        await claims.ClaimAsync(run, step, turnedOnByHand: false);

        Assert.False(switches.IsOn(Switch));
        Assert.Contains(
            "Condition feed-down cleared while step Turn on switch 'read-only' ran: switch read-only turned off.",
            logs.Messages(LogLevel.Information));
    }

    [Fact]
    public async Task The_hold_of_an_application_switch_ends_in_the_store()
    {
        var logs = new TestLogs();
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition(Condition, c => c.ForSource("feed").Heal(p => p.TurnOnSwitch(Switch).HoldAtMost(TimeSpan.FromMinutes(10)).OncePerCluster())),
            services => services.AddSingleton<ILoggerProvider>(logs),
            new HomeostatTestHostOptions { AutoAdvanceStep = null });
        host.Control.Pause();
        host.Publish("feed", SignalSeverity.Unhealthy);
        await host.WaitForConditionAsync(Condition, ConditionStatus.Active);
        var tracker = host.Services.GetRequiredService<ConditionSet>().Get(Condition)!;
        var switches = host.Services.GetRequiredService<HomeostatSwitches>();
        var claims = new SwitchClaims(switches, host.Services.GetRequiredService<SwitchOwnership>(), host.Time, logs.CreateLogger("test"));
        var run = new HealingRun(
            tracker, tracker.Definition.Plan!, new Signal("feed", SignalSeverity.Unhealthy, host.Time.GetUtcNow()),
            Condition, group: null, guardrails: null, CancellationToken.None);

        await switches.TurnOnForConditionAsync(Switch, Condition, CancellationToken.None);
        await claims.ClaimAsync(run, run.Plan.Steps[0], turnedOnByHand: false);
        await Task.Delay(100);

        for (var minute = 0; minute < 30 && switches.IsOn(Switch); minute++)
        {
            host.Time.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(20);
        }

        Assert.False(switches.IsOn(Switch));
        Assert.Null(switches.GetShared(Switch));
    }

    [Fact]
    public async Task The_hold_of_an_application_switch_leaves_alone_a_claim_made_since_without_it()
    {
        var logs = new TestLogs();
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition(Condition, c => c.ForSource("feed").Heal(p => p.TurnOnSwitch(Switch).HoldAtMost(TimeSpan.FromMinutes(10)).OncePerCluster())),
            services => services.AddSingleton<ILoggerProvider>(logs),
            new HomeostatTestHostOptions { AutoAdvanceStep = null });
        host.Control.Pause();
        host.Publish("feed", SignalSeverity.Unhealthy);
        await host.WaitForConditionAsync(Condition, ConditionStatus.Active);
        var tracker = host.Services.GetRequiredService<ConditionSet>().Get(Condition)!;
        var switches = host.Services.GetRequiredService<HomeostatSwitches>();
        var claims = new SwitchClaims(switches, host.Services.GetRequiredService<SwitchOwnership>(), host.Time, logs.CreateLogger("test"));
        var run = new HealingRun(
            tracker, tracker.Definition.Plan!, new Signal("feed", SignalSeverity.Unhealthy, host.Time.GetUtcNow()),
            Condition, group: null, guardrails: null, CancellationToken.None);

        await switches.TurnOnForConditionAsync(Switch, Condition, CancellationToken.None);
        await claims.ClaimAsync(run, run.Plan.Steps[0], turnedOnByHand: false);   // held until minute 10
        await Task.Delay(100);

        // Minute 5: the claim ends, and the condition claims the switch again, not through this hold (a plan reloaded
        // without HoldAtMost, for example).
        host.Time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(await switches.ReleaseOwnedAsync(Switch, Condition, CancellationToken.None));
        host.Time.Advance(TimeSpan.FromSeconds(1));   // a later decision than the release
        await switches.TurnOnForConditionAsync(Switch, Condition, CancellationToken.None);
        var later = switches.GetShared(Switch)!.At;

        // Minute 10: the first hold ends, but the claim it was for is gone; the later one stays.
        host.Time.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(300);
        Assert.True(switches.IsOn(Switch));
        Assert.Equal(later, switches.GetShared(Switch)?.At);
        Assert.DoesNotContain(logs.Messages(LogLevel.Warning), m => m.Contains("(HoldAtMost)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_hold_of_an_earlier_claim_does_not_cut_a_later_claim_short()
    {
        var logs = new TestLogs();
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition(Condition, c => c.ForSource("feed").Heal(p => p.TurnOnSwitch(Switch).HoldAtMost(TimeSpan.FromMinutes(10)))),
            services => services.AddSingleton<ILoggerProvider>(logs),
            new HomeostatTestHostOptions { AutoAdvanceStep = null });

        // An active condition whose plan the host's own runner leaves alone (paused): the claims are made here.
        host.Control.Pause();
        host.Publish("feed", SignalSeverity.Unhealthy);
        await host.WaitForConditionAsync(Condition, ConditionStatus.Active);
        var tracker = host.Services.GetRequiredService<ConditionSet>().Get(Condition)!;
        var switches = host.Services.GetRequiredService<HomeostatSwitches>();
        var claims = new SwitchClaims(switches, host.Services.GetRequiredService<SwitchOwnership>(), host.Time, logs.CreateLogger("test"));
        var run = new HealingRun(
            tracker, tracker.Definition.Plan!, new Signal("feed", SignalSeverity.Unhealthy, host.Time.GetUtcNow()),
            "test/" + Condition, group: null, guardrails: null, CancellationToken.None);
        var step = run.Plan.Steps[0];

        await switches.TurnOnLocal(Switch);
        await claims.ClaimAsync(run, step, turnedOnByHand: false);   // held until minute 10
        await Task.Delay(100);
        host.Time.Advance(TimeSpan.FromMinutes(5));
        await claims.ClaimAsync(run, step, turnedOnByHand: false);   // claimed again: held until minute 15
        await Task.Delay(100);

        // Minute 10: the first hold ends, but it is not the current claim any more.
        host.Time.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(200);
        Assert.True(switches.IsOn(Switch));

        // The second hold ends (a timer registered late ends a little later in simulated time, never earlier).
        for (var minute = 0; minute < 30 && switches.IsOn(Switch); minute++)
        {
            host.Time.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(20);
        }

        Assert.False(switches.IsOn(Switch));
        Assert.Single(logs.Messages(LogLevel.Warning), m => m.StartsWith("Condition feed-down: switch read-only turned off after being held for", StringComparison.Ordinal));
    }
}
