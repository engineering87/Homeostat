using Homeostat.Persistence;
using Microsoft.Extensions.Logging;

namespace Homeostat.Engine;

/// <summary>
/// This instance's view of the control state kept in the store (pause, pauses of groups, application switches, approval
/// requests):
/// read from the store at startup and every <see cref="HomeostatOptions.ControlRefreshInterval"/>, and right after
/// every change made here. Reads (<c>IsPaused</c>, <c>IsOn</c>) use the view and never wait for the store.
/// </summary>
/// <remarks>
/// It reads the store (the refresh, and the read-back after a change) and delegates the rest: the view and the order in
/// which its changes are raised to <see cref="ControlView"/>, the changes made here until the store shows them to
/// <see cref="PendingChanges"/>. They all log through this class's logger.
/// </remarks>
internal sealed class SharedControl
{
    // A store that never answers must not hold the refresh, and with it every pause and switch change, forever.
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    // The same for a write: a change that is not written in time is deferred (when it is safe) or fails.
    internal static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    private readonly IHomeostatStore _store;
    private readonly ILogger<SharedControl> _logger;
    private readonly ControlView _view;
    private readonly ControlReads _reads = new();
    private readonly PendingChanges _pending;
    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private Task<ControlState>? _pendingRead;   // guarded by _refreshing
    private long _pendingReadNumber;
    private bool _readFailing;

    private readonly object _readBackGate = new();
    private Task? _readBack;   // guarded by _readBackGate
    private bool _readBackAgain;   // guarded by _readBackGate

    public SharedControl(IHomeostatStore store, ILogger<SharedControl> logger)
    {
        _store = store;
        _logger = logger;
        _view = new ControlView(logger);
        _pending = new PendingChanges(store, _view, _reads, logger);
    }

    /// <summary>
    /// Raised after every refresh, with the previous and the new state, in the order of the changes and outside the
    /// refresh, so a handler may change the control state itself.
    /// </summary>
    public event Action<ControlState, ControlState>? Refreshed
    {
        add => _view.Changed += value;
        remove => _view.Changed -= value;
    }

    /// <summary>Whether the state has been read from the store at least once.</summary>
    public bool IsKnown => _view.IsKnown;

    public ControlState Current => _view.Current;

    /// <inheritdoc cref="PendingChanges.Known"/>
    public ControlState Known => _pending.Known;

    public bool IsSwitchOn(string name) => _view.IsSwitchOn(name);

    /// <summary>The pause of a group in this instance's view, or <c>null</c> (also before the state is first read).</summary>
    public GroupPauseState? GroupPause(string group) => _view.GroupPause(group);

    public IHomeostatStore Store => _store;

    /// <summary>Reads the state from the store; an unreachable store keeps the last known state.</summary>
    public async Task<bool> TryRefreshAsync(CancellationToken cancellationToken)
    {
        await _refreshing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ControlState next;
            long read;
            try
            {
                // One read at a time: while a read abandoned at its timeout still runs (a store blocked on I/O), the
                // refresh waits for it instead of starting another every few seconds, which would pile up threads.
                if (_pendingRead is not { IsCompleted: false })
                {
                    // Changes written after this point may be missing from what the read returns: they stay applied on top.
                    _pendingReadNumber = _reads.Next();
                    _pendingRead = Task.Run(() => _store.GetControlStateAsync(CancellationToken.None).AsTask(), CancellationToken.None);
                }

                read = _pendingReadNumber;
                next = Validate(await _pendingRead.WaitAsync(ReadTimeout, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Once when it starts failing, not at every refresh: an outage must not flood the log.
                if (!_readFailing)
                {
                    _readFailing = true;
                    _logger.LogWarning(ex, "Could not read the Homeostat control state from the store; keeping the last known state until it answers.");
                }
                else
                {
                    _logger.LogDebug(ex, "The Homeostat control state still cannot be read.");
                }

                // The writes may work even when the read does not (an unreadable record): try the pending ones anyway.
                await _pending.WriteDeferredAsync(Current, read: 0).ConfigureAwait(false);
                return false;
            }

            if (_readFailing)
            {
                _readFailing = false;
                _logger.LogInformation("The Homeostat control state can be read from the store again.");
            }

            await _pending.WriteDeferredAsync(next, read).ConfigureAwait(false);
            _pending.Show(next, read);

            return true;
        }
        finally
        {
            _refreshing.Release();
            _view.Dispatch();
        }
    }

    /// <inheritdoc cref="PendingChanges.ChangeOrDeferAsync"/>
    /// <remarks>
    /// It takes no cancellation token: a caller that gives up (a request aborted while the store is slow) must not lose a
    /// change that makes Homeostat do less. The wait is bounded by <see cref="WriteTimeout"/>. Once the store answered,
    /// the state is read back (see <see cref="ReadBackAsync"/>).
    /// </remarks>
    public async Task<bool> ChangeOrDeferAsync(
        string key,
        DateTimeOffset decidedAt,
        Func<IHomeostatStore, CancellationToken, ValueTask<bool>> change,
        Func<ControlState, ControlState> apply,
        Func<ControlState, bool> superseded,
        Func<ControlState, string?>? later = null,
        Func<ControlState, string?>? limit = null)
    {
        if (!await _pending.ChangeOrDeferAsync(key, decidedAt, change, apply, superseded, later, limit).ConfigureAwait(false))
        {
            return false;
        }

        await ReadBackAsync().ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc cref="PendingChanges.ChangeAsync"/>
    /// <remarks>Once the store took the change, the state is read back (see <see cref="ReadBackAsync"/>).</remarks>
    public async Task<bool> ChangeAsync(
        string key,
        DateTimeOffset decidedAt,
        Func<IHomeostatStore, CancellationToken, ValueTask<bool>> change,
        Func<ControlState, ControlState> apply,
        CancellationToken cancellationToken)
    {
        if (!await _pending.ChangeAsync(key, decidedAt, change, apply, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await ReadBackAsync().ConfigureAwait(false);
        return true;
    }

    // The view already shows the change: the caller does not wait behind a refresh (which may be slow) to read it back.
    // Unless the state was never read (before the refresher's first read, or without a host): then the change cannot be
    // shown until it is, so the caller waits for that read, bounded.
    private async Task ReadBackAsync()
    {
        // Coalesced: one read-back at a time, and at most one more asked for meanwhile, however many changes are made, so
        // a burst of changes on a slow store does not queue reads ahead of the periodic refresh.
        Task reading;
        lock (_readBackGate)
        {
            if (_readBack is { } running)
            {
                _readBackAgain = true;
                reading = running;
            }
            else
            {
                reading = _readBack = Task.Run(ReadBackLoopAsync, CancellationToken.None);
            }
        }

        if (!_view.IsKnown)
        {
            try
            {
                await reading.WaitAsync(ReadTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Still unknown: it applies once the state is read.
            }
        }
    }

    private async Task ReadBackLoopAsync()
    {
        while (true)
        {
            try
            {
                await TryRefreshAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Reading back the Homeostat control state failed.");
            }

            lock (_readBackGate)
            {
                if (!_readBackAgain)
                {
                    _readBack = null;   // a change made from now on starts a new read-back
                    return;
                }

                _readBackAgain = false;
            }
        }
    }

    /// <summary>
    /// Completes when no read-back is running: the one a change started, with the reads it was asked to repeat. For tests
    /// that need the store's view to stay still while they arrange an order of events.
    /// </summary>
    internal Task WhenReadBackIdleAsync()
    {
        lock (_readBackGate)
        {
            return _readBack ?? Task.CompletedTask;
        }
    }

    /// <summary>
    /// A store call that Homeostat waits for at most <paramref name="timeout"/>, even when the store blocks before
    /// returning its task (synchronous I/O, a lock): the call starts on the thread pool, never on the caller's thread.
    /// </summary>
    internal static Task<T> Bounded<T>(Func<ValueTask<T>> call, TimeSpan timeout, CancellationToken cancellationToken)
        => Task.Run(() => call().AsTask(), CancellationToken.None).WaitAsync(timeout, cancellationToken);

    /// <inheritdoc cref="Bounded{T}(Func{ValueTask{T}}, TimeSpan, CancellationToken)"/>
    internal static Task Bounded(Func<ValueTask> call, TimeSpan timeout, CancellationToken cancellationToken)
        => Task.Run(() => call().AsTask(), CancellationToken.None).WaitAsync(timeout, cancellationToken);

    /// <summary>A copy of the state with another pause.</summary>
    public static ControlState WithPause(ControlState state, PauseState? pause)
        => new() { Pause = pause, GroupPauses = state.GroupPauses, Switches = state.Switches, Approvals = state.Approvals };

    /// <summary>A copy of the state with another pause of a group (removed with <c>null</c>).</summary>
    public static ControlState WithGroupPause(ControlState state, string group, PauseState? pause)
    {
        var pauses = state.GroupPauses.Where(p => !string.Equals(p.Group, group, StringComparison.Ordinal));
        if (pause is not null)
        {
            pauses = pauses.Append(GroupPauseState.From(group, pause));
        }

        return new() { Pause = state.Pause, GroupPauses = [.. pauses.OrderBy(p => p.Group, StringComparer.Ordinal)], Switches = state.Switches, Approvals = state.Approvals };
    }

    /// <summary>The pause of a group in a state, or <c>null</c>.</summary>
    public static PauseState? GroupPauseOf(ControlState state, string group)
        => state.GroupPauses.FirstOrDefault(p => string.Equals(p.Group, group, StringComparison.Ordinal))?.ToPause();

    /// <summary>A copy of the state with a switch turned on (replacing its previous state) or, with <c>null</c>, off.</summary>
    public static ControlState WithSwitch(ControlState state, string name, SwitchState? value)
    {
        var switches = state.Switches.Where(s => !string.Equals(s.Name, name, StringComparison.Ordinal));
        if (value is not null)
        {
            switches = switches.Append(value);
        }

        return new() { Pause = state.Pause, GroupPauses = state.GroupPauses, Switches = [.. switches.OrderBy(s => s.Name, StringComparer.Ordinal)], Approvals = state.Approvals };
    }

    internal static ControlState Validate(ControlState? state)
    {
        // A custom store returning an incomplete state is treated like a failed read, not trusted.
        // A group pause without its group could be a person's pause of any group: not trusted either (fail closed).
        if (state?.Switches is null || state.Approvals is null || state.GroupPauses is null
            || state.Switches.Any(s => s?.Name is null) || state.Approvals.Any(a => a?.Request is null)
            || state.GroupPauses.Any(p => p?.Group is null))
        {
            throw new InvalidDataException("The store returned an incomplete control state.");
        }

        return state;
    }
}
