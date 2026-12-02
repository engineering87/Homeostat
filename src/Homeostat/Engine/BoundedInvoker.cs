using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Homeostat.Engine;

/// <summary>
/// Calls to the application's code during a healing step (actions, compensating actions, verifiers) that Homeostat stops
/// waiting for at a deadline, even when they ignore their token: a stuck call (a blocking call, a lost cancellation)
/// cannot hold the run, the concurrency slot or the shutdown.
/// </summary>
/// <remarks>
/// A call still running a moment after its deadline is abandoned: its step keeps its services until it ends, and the same
/// call is not started again meanwhile. Each abandoned call may hold a thread (it may be blocked), and a plan that runs
/// again after every cooldown would otherwise pile them up until the application runs out of threads.
/// </remarks>
internal sealed class BoundedInvoker(ILogger logger)
{
    // How long a call that honours its cancellation token gets to end (real time) before it counts as abandoned.
    private static readonly TimeSpan CancellationGrace = TimeSpan.FromMilliseconds(250);

    // Abandoned calls still running, by condition and call ("{condition}/{what}").
    private readonly ConcurrentDictionary<string, Task> _abandoned = new(StringComparer.Ordinal);

    /// <summary>The call <paramref name="what"/> of <paramref name="condition"/>, abandoned earlier and still running, or <c>null</c>.</summary>
    public Task? StillRunning(string condition, string what)
        => _abandoned.TryGetValue(Key(condition, what), out var call) && !call.IsCompleted ? call : null;

    /// <summary>
    /// Runs <paramref name="work"/> off the caller's thread and waits for it until <paramref name="deadline"/>; a call
    /// still running a moment after it is abandoned (see <see cref="AbandonIfStillRunningAsync"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">The same call, abandoned earlier, is still running: not started again.</exception>
    /// <exception cref="OperationCanceledException">The deadline passed.</exception>
    public async Task RunAsync(string condition, string what, Func<Task> work, CancellationToken deadline, StepScope scope)
    {
        if (StillRunning(condition, what) is not null)
        {
            throw new InvalidOperationException($"{what} is not started: its previous call, abandoned at its timeout, is still running.");
        }

        var task = Task.Run(work, CancellationToken.None);
        try
        {
            await task.WaitAsync(deadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            await AbandonIfStillRunningAsync(condition, what, task, scope).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Called once Homeostat stopped waiting for <paramref name="call"/>: a call that honours its token ends a moment
    /// after the cancellation; one still running after that moment is abandoned. Its step keeps its services until it
    /// ends, the same call is not started again meanwhile, and an error is logged.
    /// </summary>
    public async Task AbandonIfStillRunningAsync(string condition, string what, Task call, StepScope scope)
    {
        if (!call.IsCompleted)
        {
            await Task.WhenAny(call, Task.Delay(CancellationGrace)).ConfigureAwait(false);
        }

        // Observed, so its eventual failure is not an unobserved task exception.
        call.ObserveFailure();
        if (call.IsCompleted)
        {
            return;
        }

        var key = Key(condition, what);
        _abandoned[key] = call;
        _ = call.ContinueWith(t => _abandoned.TryRemove(new KeyValuePair<string, Task>(key, t)), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        scope.Hold(call);
        logger.LogError(
            "Condition {Condition}: {What} did not stop when canceled and is still running; Homeostat no longer waits for it. "
            + "Pass the cancellation token to every call it makes.", condition, what);
    }

    private static string Key(string condition, string what) => $"{condition}/{what}";
}
