using Homeostat.Engine;
using Homeostat.Persistence;
using Microsoft.Extensions.Logging;

namespace Homeostat.Tests;

/// <summary>
/// How <see cref="SharedControl"/> reads the store, tested on the component itself: what an outage logs, and what the view
/// shows of an odd state.
/// </summary>
public class SharedControlReadTests
{
    private static SharedControl Create(IHomeostatStore store, TestLogs logs)
    {
        var factory = new LoggerFactory([logs], new LoggerFilterOptions { MinLevel = LogLevel.Debug });
        return new SharedControl(store, factory.CreateLogger<SharedControl>());
    }

    [Fact]
    public async Task An_outage_logs_one_warning_then_debug_entries_and_its_end_once()
    {
        const string Failing = "Could not read the Homeostat control state from the store; keeping the last known state until it answers.";
        const string Still = "The Homeostat control state still cannot be read.";
        const string Back = "The Homeostat control state can be read from the store again.";
        var store = new FaultyStore();
        var logs = new TestLogs();
        var control = Create(store, logs);

        Assert.True(await control.TryRefreshAsync(CancellationToken.None));
        store.Fail(nameof(IHomeostatStore.GetControlStateAsync));
        for (var i = 0; i < 3; i++)
        {
            Assert.False(await control.TryRefreshAsync(CancellationToken.None));
        }

        store.Heal();
        Assert.True(await control.TryRefreshAsync(CancellationToken.None));
        Assert.True(await control.TryRefreshAsync(CancellationToken.None));

        // An outage must not flood the log: one warning when it starts, debug while it lasts, and its end said once.
        Assert.Equal(
            [(LogLevel.Warning, Failing), (LogLevel.Debug, Still), (LogLevel.Debug, Still), (LogLevel.Information, Back)],
            logs.Entries.Where(e => e.Message is Failing or Still or Back).Select(e => (e.Level, e.Message)));

        // The next outage is a new one: a warning again.
        store.Fail(nameof(IHomeostatStore.GetControlStateAsync));
        Assert.False(await control.TryRefreshAsync(CancellationToken.None));
        Assert.Equal(2, logs.Entries.Count(e => e.Level == LogLevel.Warning && e.Message == Failing));
    }

    [Fact]
    public async Task Of_two_pauses_of_one_group_in_the_store_the_later_decision_counts()
    {
        var at = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var store = new FaultyStore
        {
            // A store whose record holds two pauses of the same group (a custom store, or one written by hand).
            ReadControlState = state => new ControlState
            {
                Pause = state.Pause,
                Switches = state.Switches,
                Approvals = state.Approvals,
                GroupPauses =
                [
                    new GroupPauseState { Group = "reports", At = at.AddMinutes(5), By = "later", Until = at.AddHours(2) },
                    new GroupPauseState { Group = "reports", At = at, By = "earlier", Until = at.AddHours(1) },
                ],
            },
        };
        var control = Create(store, new TestLogs());

        Assert.True(await control.TryRefreshAsync(CancellationToken.None));

        var pause = control.GroupPause("reports");
        Assert.NotNull(pause);
        Assert.Equal("later", pause.By);
        Assert.Equal(at.AddHours(2), pause.Until);
    }
}
