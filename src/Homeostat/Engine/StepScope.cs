using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Homeostat.Engine;

/// <summary>The services of one healing step, kept until the calls it abandoned have ended.</summary>
internal sealed class StepScope(AsyncServiceScope scope, ILogger logger) : IAsyncDisposable
{
    private readonly List<Task> _held = [];

    public IServiceProvider ServiceProvider => scope.ServiceProvider;

    /// <summary>Keeps the step's services alive until <paramref name="task"/> ends: it still uses them.</summary>
    public void Hold(Task task)
    {
        lock (_held)
        {
            _held.Add(task);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] held;
        lock (_held)
        {
            held = [.. _held];
        }

        if (held.All(t => t.IsCompleted))
        {
            try
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The step's outcome is already decided: a service that fails to dispose must not turn a healed
                // run into a failed one.
                logger.LogWarning(ex, "Disposing the services of a healing step failed.");
            }

            return;
        }

        _ = Task.WhenAll(held).ContinueWith(
            async _ =>
            {
                try
                {
                    await scope.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Disposing the services of an abandoned step failed.");
                }
            },
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }
}
