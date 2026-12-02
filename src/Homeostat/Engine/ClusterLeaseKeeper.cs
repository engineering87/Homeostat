using Homeostat.Coordination;
using Microsoft.Extensions.Logging;

namespace Homeostat.Engine;

/// <summary>
/// The leases that make a cluster plan (<c>OncePerCluster</c>) run on one instance at a time: acquired before the run,
/// released after it, or kept for the cooldown when the plan state could not be saved.
/// </summary>
internal sealed class ClusterLeaseKeeper(
    IHomeostatCoordinator coordinator,
    HomeostatOptions options,
    TimeProvider timeProvider,
    ILogger logger,
    StoreFailureLog storeFailures)
{
    // Lease requests that may outlive the wait for them, per lease (see InFlight).
    private readonly InFlight<IHomeostatLease?> _requests = new();

    /// <summary>
    /// The lease of the condition's plan, or <c>null</c> when the plan must not run here: it runs on another instance, or
    /// the coordinator is unavailable (fail closed, like the store: without the lease another instance could run the
    /// same plan). Both are logged.
    /// </summary>
    public async Task<IHomeostatLease?> TryAcquireAsync(string condition, CancellationToken cancellationToken)
    {
        IHomeostatLease? lease;
        try
        {
            // Bounded; a lease that arrives after Homeostat stopped waiting is released at once, or its renewal would
            // keep every other instance from running the plan. While a request abandoned at its timeout still runs, no
            // other is started (each may hold a blocked thread): fail closed at once instead.
            var leaseName = $"plan:{condition}";
            if (_requests.IsRunning(leaseName))
            {
                throw new TimeoutException("The previous lease request, abandoned at its timeout, has not returned yet.");
            }

            var acquiring = _requests.Start(
                leaseName, () => coordinator.TryAcquireAsync(leaseName, options.ClusterLeaseDuration, cancellationToken).AsTask());
            try
            {
                lease = await acquiring.WaitAsync(SharedControl.WriteTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                acquiring.ContinueWith(
                    static t => t.IsCompletedSuccessfully && t.Result is { } late ? late.DisposeAsync().AsTask() : Task.CompletedTask,
                    CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap()
                    .ObserveFailure();
                throw;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            storeFailures.Log(condition, ex, "Condition {Condition}: the coordinator is unavailable; not starting the cluster plan.");
            return null;
        }

        if (lease is null)
        {
            logger.LogDebug("Condition {Condition}: the plan is running on another instance.", condition);
        }

        return lease;
    }

    /// <summary>Releases the lease after the run, waiting a bounded time; a failure is logged (the lease then expires).</summary>
    public async Task ReleaseAsync(IHomeostatLease lease, string condition)
    {
        try
        {
            await SharedControl.Bounded(() => lease.DisposeAsync(), SharedControl.WriteTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Condition {Condition}: could not release the cluster lease; it will expire.", condition);
        }
    }

    /// <summary>
    /// Keeps holding the lease for the cooldown, then releases it. For a run whose plan state was not saved: the cooldown
    /// exists only in this instance's memory, and releasing the lease at once would let another instance run the plan
    /// again. Not counted by <see cref="HealingRunner.WhenIdleAsync"/>: it lasts as long as the cooldown, and ends when
    /// the host stops.
    /// </summary>
    public void KeepForCooldown(IHomeostatLease lease, TimeSpan cooldown, string condition, CancellationToken hostStopping)
    {
        logger.LogWarning("Condition {Condition}: the plan state was not saved; keeping the cluster lease for the cooldown ({Cooldown}).", condition, cooldown);
        _ = Task.Run(async () =>
        {
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(hostStopping, lease.Lost);
                await Task.Delay(cooldown, timeProvider, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopping, or the lease was lost anyway.
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Condition {Condition}: could not wait for the cooldown; releasing the cluster lease now.", condition);
            }

            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Condition {Condition}: could not release the cluster lease; it will expire.", condition);
            }
        }, CancellationToken.None);
    }
}
