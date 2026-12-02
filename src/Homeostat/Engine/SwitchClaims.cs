using System.Collections.Concurrent;
using Homeostat.Conditions;
using Homeostat.Healing;
using Microsoft.Extensions.Logging;

namespace Homeostat.Engine;

/// <summary>
/// The switches that steps turn on (<c>SwitchToResetOnClear</c>): which ones the condition owns, so they are turned off
/// when it clears, and the longest hold (<c>HoldAtMost</c>).
/// </summary>
internal sealed class SwitchClaims(
    HomeostatSwitches switches,
    SwitchOwnership ownership,
    TimeProvider timeProvider,
    ILogger logger)
{
    // Claims of switches with HoldAtMost, numbered per condition and switch.
    private readonly ConcurrentDictionary<string, long> _holds = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the step's switch is already on without any condition owning it: a person turned it on, and the step must
    /// not take it over, or the condition clearing would turn it off against their decision. (A cluster plan's switch is
    /// an application switch, whose owner the store records: see <see cref="HomeostatSwitches"/>.)
    /// </summary>
    public bool TurnedOnByHand(HealingRun run, HealingStep step)
        => !run.IsCluster && step.SwitchToResetOnClear is { } resettable && switches.IsOn(resettable)
            && !ownership.IsOwned(resettable) && switches.GetShared(resettable)?.Condition is null;

    /// <summary>
    /// Claims the switch of a step whose action ran, unless a person had turned it on (<paramref name="turnedOnByHand"/>,
    /// checked before the action): only switches Homeostat actually turned on are turned off when the condition clears.
    /// </summary>
    public async Task ClaimAsync(HealingRun run, HealingStep step, bool turnedOnByHand)
    {
        if (step.SwitchToResetOnClear is not { } switchName || turnedOnByHand)
        {
            return;
        }

        var name = run.Name;
        var cluster = run.IsCluster;
        if (!cluster)
        {
            ownership.Claim(switchName, name);
        }

        if (step.MaxHold is { } maxHold)
        {
            // Not the run's token: the run ends (and a cluster run releases its lease) long before the hold does.
            LimitHold(name, switchName, cluster, maxHold, run.HostStopping);
        }

        // The condition may have cleared while the step ran (after the engine released its switches): then nobody
        // would turn this one off.
        if (run.Tracker.Snapshot().Status != ConditionStatus.Active)
        {
            var released = cluster ? await TryReleaseSharedAsync(name).ConfigureAwait(false) : ReleaseLocal(name);
            foreach (var free in released)
            {
                logger.LogInformation("Condition {Condition} cleared while step {Step} ran: switch {Switch} turned off.", name, step.Name, free);
            }
        }
    }

    /// <summary>Turns off the application switches this condition's cluster plan turned on here; a store failure is logged.</summary>
    private async Task<IReadOnlyList<string>> TryReleaseSharedAsync(string condition)
    {
        try
        {
            return await switches.ReleaseSharedAsync(condition, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The step worked: a store failure here must not turn a healed run into a failed one.
            logger.LogError(ex, "Condition {Condition} cleared, but its application switches could not be turned off in the store.", condition);
            return [];
        }
    }

    /// <summary>Turns off the instance switches only this condition held; returns them.</summary>
    private IReadOnlyList<string> ReleaseLocal(string condition)
    {
        var released = new List<string>();
        foreach (var free in ownership.Release(condition))
        {
            if (switches.TurnOffLocal(free))
            {
                released.Add(free);
            }
        }

        return released;
    }

    /// <summary>
    /// Turns the switch off after its longest hold, if the condition still holds it then (see HoldAtMost). Not counted by
    /// <see cref="HealingRunner.WhenIdleAsync"/>: it lasts as long as the hold, and ends when the host stops.
    /// </summary>
    private void LimitHold(string condition, string switchName, bool cluster, TimeSpan hold, CancellationToken hostStopping)
    {
        // This claim only: a later run of the same condition that claims the switch again starts its own hold, and this
        // timer must not cut it short.
        var claimKey = $"{condition}/{switchName}";
        var claim = _holds.AddOrUpdate(claimKey, 1, static (_, n) => n + 1);
        var claimedAt = cluster ? switches.GetShared(switchName)?.At : null;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(hold, timeProvider, hostStopping).ConfigureAwait(false);
                if (!_holds.TryGetValue(claimKey, out var current) || current != claim)
                {
                    return;
                }

                var released = cluster
                    ? await switches.ReleaseOwnedAsync(switchName, condition, CancellationToken.None, claimedAt).ConfigureAwait(false)
                    : ownership.Release(condition, switchName) && switches.TurnOffLocal(switchName);
                if (released)
                {
                    logger.LogWarning(
                        "Condition {Condition}: switch {Switch} turned off after being held for {Hold} (HoldAtMost); the plan runs again after its cooldown if the condition is still active.",
                        condition, switchName, hold);
                }
            }
            catch (OperationCanceledException)
            {
                // The application is stopping.
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Condition {Condition}: switch {Switch} could not be turned off at the end of its hold.", condition, switchName);
            }
        }, CancellationToken.None);
    }
}
