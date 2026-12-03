namespace Homeostat.Engine;

/// <summary>
/// Numbers the reads of the control state from the store, so a change answered after a read started is known to be
/// missing from it, and stays applied on top of it (see <see cref="DeferredState.IsVisibleIn"/>).
/// </summary>
internal sealed class ControlReads
{
    private long _last;

    /// <summary>Numbers a read that starts now (from 1).</summary>
    public long Next() => Interlocked.Increment(ref _last);

    /// <summary>The number of the first read that starts from now on: it sees whatever the store answered before.</summary>
    public long NextToStart => Volatile.Read(ref _last) + 1;
}
