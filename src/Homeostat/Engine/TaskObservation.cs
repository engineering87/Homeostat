namespace Homeostat.Engine;

/// <summary>Helpers for tasks Homeostat stops waiting for.</summary>
internal static class TaskObservation
{
    /// <summary>
    /// Observes the eventual failure of a task nobody awaits any more (abandoned at its timeout, or started in the
    /// background), so it is not reported as an unobserved task exception.
    /// </summary>
    public static void ObserveFailure(this Task task)
        => _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
