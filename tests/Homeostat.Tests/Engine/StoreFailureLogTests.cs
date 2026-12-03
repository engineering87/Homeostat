using Homeostat.Engine;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Homeostat.Tests;

/// <summary>Store failures are logged as an error at most once a minute per condition, as debug in between.</summary>
public class StoreFailureLogTests
{
    private const string Message = "Condition {Condition}: the store is unavailable.";

    [Fact]
    public void A_failure_is_an_error_again_once_a_full_minute_has_passed()
    {
        var logs = new TestLogs();
        var time = new FakeTimeProvider();
        var log = new StoreFailureLog(logs.CreateLogger("test"), time);
        var failure = new InvalidOperationException("down");

        log.Log("feed-down", failure, Message);
        time.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
        log.Log("feed-down", failure, Message);
        time.Advance(TimeSpan.FromTicks(1));
        log.Log("feed-down", failure, Message);

        Assert.Equal([LogLevel.Error, LogLevel.Debug, LogLevel.Error], logs.Entries.Select(e => e.Level));
        Assert.All(logs.Entries, e => Assert.Same(failure, e.Exception));
    }

    [Fact]
    public void Each_condition_has_its_own_minute()
    {
        var logs = new TestLogs();
        var log = new StoreFailureLog(logs.CreateLogger("test"), new FakeTimeProvider());
        var failure = new InvalidOperationException("down");

        log.Log("feed-down", failure, Message);
        log.Log("orders-slow", failure, Message);
        log.Log("feed-down", failure, Message);

        Assert.Equal(
            ["Error feed-down", "Error orders-slow", "Debug feed-down"],
            logs.Entries.Select(e => $"{e.Level} {e.Message.Split(':')[0]["Condition ".Length..]}"));
    }
}
