using System.Collections.Concurrent;
using Homeostat.Persistence;
using Microsoft.Extensions.Logging;

namespace Homeostat.Engine;

/// <summary>
/// This instance's view of the control state, which every read (<c>IsPaused</c>, <c>IsOn</c>) uses without waiting for
/// the store, and its changes, raised in the order they happened. Part of <see cref="SharedControl"/>.
/// </summary>
internal sealed class ControlView(ILogger logger)
{
    private static readonly Snapshot Empty = new(ControlState.Empty);

    // Null until the state has been read once: until then nobody knows whether Homeostat is paused.
    private volatile Snapshot? _snapshot;

    private readonly ConcurrentQueue<(ControlState Previous, ControlState Next)> _changes = new();
    private int _dispatching;

    /// <summary>
    /// Guards replacing the view, and registering the pending changes applied to it (<see cref="PendingChanges"/>): never
    /// held across a store call, so a change made here applies at once.
    /// </summary>
    public object Gate { get; } = new();

    /// <summary>
    /// Raised after every change of the view, with the previous and the new state, in the order of the changes and outside
    /// the gate, so a handler may change the control state itself.
    /// </summary>
    public event Action<ControlState, ControlState>? Changed;

    /// <summary>Whether the state has been read from the store at least once.</summary>
    public bool IsKnown => _snapshot is not null;

    /// <summary>The view, or an empty state before the state is first read.</summary>
    public ControlState Current => (_snapshot ?? Empty).State;

    /// <summary>The view, or <c>null</c> before the state is first read.</summary>
    public ControlState? KnownState => _snapshot?.State;

    public bool IsSwitchOn(string name) => (_snapshot ?? Empty).Switches.Contains(name);

    /// <summary>The pause of a group in the view, or <c>null</c> (also before the state is first read).</summary>
    public GroupPauseState? GroupPause(string group) => (_snapshot ?? Empty).GroupPauses.GetValueOrDefault(group);

    /// <summary>Replaces the view; under <see cref="Gate"/>, which keeps the queued changes in the order they happened.</summary>
    public void Replace(ControlState next)
    {
        var previous = Current;
        _snapshot = new Snapshot(next);
        _changes.Enqueue((previous, next));
    }

    /// <summary>
    /// Raises the queued changes. One thread at a time; a handler that changes the state queues its own change, which the
    /// same thread raises next, instead of waiting for itself.
    /// </summary>
    public void Dispatch()
    {
        while (!_changes.IsEmpty && Interlocked.CompareExchange(ref _dispatching, 1, 0) == 0)
        {
            try
            {
                while (_changes.TryDequeue(out var change))
                {
                    try
                    {
                        Changed?.Invoke(change.Previous, change.Next);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Applying the Homeostat control state failed.");
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _dispatching, 0);
            }
        }
    }

    private sealed class Snapshot(ControlState state)
    {
        public ControlState State { get; } = state;

        public HashSet<string> Switches { get; } = state.Switches.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);

        // Read for every triggering signal of a condition in a group: a lookup, not a scan. (A store returning two pauses
        // of one group: the later decision counts.)
        public Dictionary<string, GroupPauseState> GroupPauses { get; } = state.GroupPauses
            .GroupBy(p => p.Group, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.MaxBy(p => p.At)!, StringComparer.Ordinal);
    }
}
