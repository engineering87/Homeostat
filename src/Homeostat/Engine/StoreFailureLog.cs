using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Homeostat.Engine;

/// <summary>
/// Logs the store and coordinator failures of runs: as an error at most once a minute per condition, as debug in
/// between, so an outage does not log one error per triggering signal.
/// </summary>
internal sealed class StoreFailureLog(ILogger logger, TimeProvider timeProvider)
{
    private static readonly TimeSpan ErrorInterval = TimeSpan.FromMinutes(1);

    // Last time a failure was logged as an error, per condition.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastErrors = new(StringComparer.Ordinal);

    /// <summary>Logs <paramref name="exception"/>; <paramref name="message"/> has one placeholder, the condition.</summary>
    public void Log(string condition, Exception exception, string message)
    {
        var now = timeProvider.GetUtcNow();
        if (_lastErrors.TryGetValue(condition, out var last) && now - last < ErrorInterval)
        {
            logger.LogDebug(exception, message, condition);
            return;
        }

        _lastErrors[condition] = now;
        logger.LogError(exception, message, condition);
    }
}
