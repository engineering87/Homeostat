using Homeostat.Coordination;

namespace Homeostat.Tests;

/// <summary>
/// A coordinator that grants every lease unless told otherwise: it can be down, refuse (the plan runs elsewhere), lose
/// the leases it granted, or fail to release them. Records what happened to each lease.
/// </summary>
internal sealed class ScriptedCoordinator : IHomeostatCoordinator
{
    private readonly CancellationTokenSource _lost = new();
    private int _acquired;
    private int _released;

    /// <summary>Every request throws, as when the coordinator is unreachable.</summary>
    public volatile bool Down;

    /// <summary>Every request returns no lease: another instance holds it.</summary>
    public volatile bool HeldElsewhere;

    /// <summary>Releasing a lease throws.</summary>
    public volatile bool ReleaseFails;

    /// <summary>When set, each request answers only once this task completes, ignoring its token: a coordinator that hangs.</summary>
    public Task? Answer { get; set; }

    public int Acquired => Volatile.Read(ref _acquired);

    public int Released => Volatile.Read(ref _released);

    /// <summary>Completes when a lease is released (or its release fails).</summary>
    public TaskCompletionSource ReleaseAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Cancels <see cref="IHomeostatLease.Lost"/> of every lease granted so far and later.</summary>
    public void LoseAll() => _lost.Cancel();

    public ValueTask<IHomeostatLease?> TryAcquireAsync(string resource, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        if (Answer is { } answer)
        {
            return new ValueTask<IHomeostatLease?>(AnswerLateAsync(answer));
        }

        return Acquire();
    }

    private async Task<IHomeostatLease?> AnswerLateAsync(Task answer)
    {
        await answer.ConfigureAwait(false);
        return await Acquire().ConfigureAwait(false);
    }

    private ValueTask<IHomeostatLease?> Acquire()
    {
        if (Down)
        {
            throw new InvalidOperationException("coordinator down");
        }

        if (HeldElsewhere)
        {
            return ValueTask.FromResult<IHomeostatLease?>(null);
        }

        Interlocked.Increment(ref _acquired);
        return ValueTask.FromResult<IHomeostatLease?>(new Lease(this));
    }

    private sealed class Lease(ScriptedCoordinator owner) : IHomeostatLease
    {
        public CancellationToken Lost => owner._lost.Token;

        public ValueTask DisposeAsync()
        {
            owner.ReleaseAttempted.TrySetResult();
            if (owner.ReleaseFails)
            {
                throw new InvalidOperationException("coordinator down (release)");
            }

            Interlocked.Increment(ref owner._released);
            return ValueTask.CompletedTask;
        }
    }
}
