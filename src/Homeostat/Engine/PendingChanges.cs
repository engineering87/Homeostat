using System.Collections.Concurrent;
using Homeostat.Persistence;
using Microsoft.Extensions.Logging;

namespace Homeostat.Engine;

/// <summary>
/// The changes of the control state made on this instance and kept until the store shows them: applied to the view at
/// once, written to the store (again at every refresh for a change in the safe direction the store did not take), and
/// dropped when a read shows them or a newer decision. Each change has an explicit lifecycle (<see cref="DeferredState"/>).
/// Part of <see cref="SharedControl"/>, which reads the store and owns the read-back after a change.
/// </summary>
internal sealed class PendingChanges(IHomeostatStore store, ControlView view, ControlReads reads, ILogger logger)
{
    private readonly IHomeostatStore _store = store;
    private readonly ControlView _view = view;
    private readonly ControlReads _reads = reads;
    private readonly ILogger _logger = logger;

    // Changes in the safe direction (a pause, a switch turned off) that the store could not take: they apply to this
    // instance at once, are written at every refresh until the store takes them, and are dropped when the store shows
    // a newer decision. Keyed by what they change ("pause", "group-pause:{group}", "switch:{name}"): the latest intent
    // wins.
    private readonly ConcurrentDictionary<string, Deferred> _deferred = new(StringComparer.Ordinal);

    private readonly InFlight<bool> _writes = new();

    /// <summary>
    /// What this instance knows of the state: the view or, before the state is first read, the changes made here that
    /// are still pending, applied to an empty state. Limits are checked against it (decision G4): before the first read
    /// the view is empty, but every pending change is an entry and a write of its own.
    /// </summary>
    public ControlState Known
    {
        get
        {
            lock (_view.Gate)
            {
                return KnownLocked();
            }
        }
    }

    // Under the view's gate.
    private ControlState KnownLocked() => _view.KnownState ?? ApplyPending(ControlState.Empty, read: 0);

    /// <summary>
    /// Shows a state read from the store (numbered <paramref name="read"/>), with what the read may not show yet on top:
    /// the changes still pending, and those answered after the read started.
    /// </summary>
    public void Show(ControlState state, long read)
    {
        lock (_view.Gate)
        {
            _view.Replace(ApplyPending(state, read));
        }
    }

    /// <summary>
    /// Applies a change in the safe direction (a pause, a switch turned off, a release): at once to this instance,
    /// whatever the store does, then written to the store; a change the store does not take in time is written again at
    /// every refresh until it does, unless the store shows a newer decision first (<paramref name="superseded"/>).
    /// </summary>
    /// <remarks>
    /// It takes no cancellation token: a caller that gives up (a request aborted while the store is slow) must not lose a
    /// change that makes Homeostat do less. The wait is bounded by <see cref="SharedControl.WriteTimeout"/>.
    /// </remarks>
    /// <param name="key">What the change is about ("pause", "switch:{name}").</param>
    /// <param name="decidedAt">When the change was decided: the store orders decisions by this time.</param>
    /// <param name="change">Writes the change; <c>false</c> when the store holds a later decision.</param>
    /// <param name="apply">The same change, applied to this instance's view.</param>
    /// <param name="superseded">Whether a state read from the store shows a newer decision.</param>
    /// <param name="later">
    /// When the store refuses the change: describes the later decision the store shows, or returns <c>null</c> when the
    /// store already shows the safe state (nothing to warn about).
    /// </param>
    /// <param name="limit">
    /// A limit of the store (the number of groups paused at once): says why a state does not admit the change, or returns
    /// <c>null</c>. Checked against what this instance knows (<see cref="Known"/>) before the change applies; and when the
    /// store's write fails with <see cref="InvalidOperationException"/>, a state read from the store that does not admit
    /// the change tells the store's refusal from an outage. A refused change is dropped and no longer applies here.
    /// </param>
    /// <returns>
    /// <c>true</c> if the store answered now (it took the change, or refused it for a later decision, which is logged
    /// as a warning); <c>false</c> if it is deferred.
    /// </returns>
    /// <exception cref="InvalidOperationException">The change is over the <paramref name="limit"/>, here or in the store.</exception>
    public async Task<bool> ChangeOrDeferAsync(
        string key,
        DateTimeOffset decidedAt,
        Func<IHomeostatStore, CancellationToken, ValueTask<bool>> change,
        Func<ControlState, ControlState> apply,
        Func<ControlState, bool> superseded,
        Func<ControlState, string?>? later = null,
        Func<ControlState, string?>? limit = null)
    {
        var deferred = new Deferred(change, apply, superseded, DeferredState.Pending) { DecidedAt = decidedAt, IsSafe = true, Later = later, Limit = limit };
        lock (_view.Gate)
        {
            // Checked under the gate with the registration: concurrent changes cannot pass the limit together.
            if (limit?.Invoke(KnownLocked()) is { } refused)
            {
                throw new InvalidOperationException(refused);
            }

            // Registered before the view changes, so a refresh that read the store earlier applies it on top too.
            _deferred[key] = deferred;
            if (_view.IsKnown)
            {
                _view.Replace(apply(_view.Current));
            }
        }

        _view.Dispatch();
        var written = await TryWriteAsync(key, deferred).ConfigureAwait(false);
        if (written == Write.OverLimit)
        {
            if (await ReadOverLimitAsync(key, deferred).ConfigureAwait(false) is { } refused)
            {
                Drop(key, deferred, refused.State, refused.Read);
                throw new InvalidOperationException(refused.Reason, deferred.LimitError);
            }

            written = Write.Pending;   // not confirmed: an outage, retried at every refresh
        }

        if (written == Write.Pending)
        {
            _logger.LogWarning("The Homeostat store did not take a change ({Change}): it applies to this instance now and is retried at every refresh.", Safe(key));
            return false;
        }

        if (deferred.State.Status == DeferredStatus.Refused)
        {
            // The caller waits for the store anyway: the warning is logged before it returns.
            await ReportRefusedAsync(key, deferred).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// A change in the safe direction that the store refused because it holds a later decision (decision order, S2: a
    /// resume or a turn-on decided after it, possibly on an instance whose clock is ahead). The store is right, but the
    /// person who paused or turned off must learn that their change does not stand: logged as a warning naming what
    /// the store holds. Bounded, never throws.
    /// </summary>
    private async Task ReportRefusedAsync(string key, Deferred deferred)
    {
        if (Volatile.Read(ref deferred.Reported) == 1)
        {
            return;
        }

        ControlState? state;
        try
        {
            state = SharedControl.Validate(await SharedControl.Bounded(() => _store.GetControlStateAsync(CancellationToken.None), SharedControl.ReadTimeout, CancellationToken.None).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read what the Homeostat store holds instead of a refused change ({Change}).", Safe(key));
            state = null;
        }

        ReportRefused(key, deferred, state);
    }

    // With the state the store holds now (null when it could not be read).
    private void ReportRefused(string key, Deferred deferred, ControlState? state)
    {
        if (Interlocked.Exchange(ref deferred.Reported, 1) == 1)
        {
            return;
        }

        var later = state is null
            ? "a later decision about the same thing (the store could not be read to name it)"
            : deferred.Later is { } describe ? describe(state) : "a later decision about the same thing";
        if (later is null)
        {
            // The store already shows the safe state (released or paused meanwhile): nothing is lost.
            _logger.LogDebug("A Homeostat change ({Change}) was not written: the store already shows it.", Safe(key));
            return;
        }

        _logger.LogWarning(
            "The Homeostat store refused a change ({Change}) decided at {DecidedAt:O}: it holds a later decision ({Later}). "
            + "Decisions are ordered by the clocks of the instances that took them; the change no longer applies once this instance reads the store again.",
            Safe(key), deferred.DecidedAt, later.ReplaceLineEndings(" "));
    }

    // A switch name may come from an HTTP request: a line break must not start a fake log entry.
    private static string Safe(string value) => value.ReplaceLineEndings(" ");

    private enum Write
    {
        /// <summary>Not written (the store failed or did not answer in time): still pending.</summary>
        Pending,

        /// <summary>The store answered: it took the change, or refused it for a later decision (<see cref="DeferredStatus.Refused"/>).</summary>
        Answered,

        /// <summary>
        /// The store failed with <see cref="InvalidOperationException"/>, as it does for a change over its limit, but also
        /// as some stores and clients do in an outage: still pending until a read of the store confirms the limit.
        /// </summary>
        OverLimit,
    }

    /// <summary>
    /// After a write failed with <see cref="InvalidOperationException"/>: reads the store (bounded) and returns why it
    /// refuses the change, with the state read and its number, or <c>null</c> when the state it holds admits the change or
    /// cannot be read (then it was an outage, or room was made meanwhile: the change stays pending, fail closed).
    /// </summary>
    private async Task<(string Reason, ControlState State, long Read)?> ReadOverLimitAsync(string key, Deferred deferred)
    {
        try
        {
            // Numbered like a refresh's read: changes written after this point stay applied on top of it.
            var read = _reads.Next();
            var state = SharedControl.Validate(await SharedControl.Bounded(() => _store.GetControlStateAsync(CancellationToken.None), SharedControl.ReadTimeout, CancellationToken.None).ConfigureAwait(false));
            return deferred.Limit?.Invoke(state) is { } reason ? (reason, state, read) : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the Homeostat store to check a failed change ({Change}) against its limit.", Safe(key));
            return null;
        }
    }

    /// <summary>
    /// Drops a change the store refused for its limit: it no longer applies here (the store will never hold it, and
    /// retrying it at every refresh would keep, on this instance alone, a change the cluster does not have). With the
    /// state just read, the view is rebuilt from it without the change; a refresh rebuilds it itself.
    /// </summary>
    /// <returns>Whether this call dropped it (not a concurrent one, nor a newer change of the same thing).</returns>
    private bool Drop(string key, Deferred deferred, ControlState? state, long read)
    {
        bool dropped;
        lock (_view.Gate)
        {
            dropped = _deferred.TryRemove(new KeyValuePair<string, Deferred>(key, deferred));
            if (dropped && state is not null && _view.IsKnown)
            {
                _view.Replace(ApplyPending(state, read));
            }
        }

        _view.Dispatch();
        return dropped;
    }

    // Writes one change; on success, records which reads may still miss it.
    private async Task<Write> TryWriteAsync(string key, Deferred deferred)
    {
        bool applied;
        try
        {
            // One write at a time per change, and per thing changed: while a write abandoned at its timeout still runs
            // (a store blocked on I/O), retries wait for it instead of starting another, also when a newer change of the
            // same thing (a release asked again) replaced the change it was writing.
            var write = deferred.Writing;
            if (write is null || write.IsCompleted)
            {
                if (_writes.IsRunning(key))
                {
                    return Write.Pending;   // tried again at the next refresh
                }

                write = _writes.Start(key, () => deferred.Change(_store, CancellationToken.None).AsTask());
                deferred.Writing = write;
            }

            applied = await write.WaitAsync(SharedControl.WriteTimeout).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (deferred.Limit is not null)
        {
            // How a store refuses a change over its limit (IHomeostatStore.TrySetGroupPauseAsync); the caller confirms it
            // with a read, since a store or its client may throw the same type in an outage.
            _logger.LogDebug(ex, "Writing a Homeostat change ({Change}) failed; checking the store's limit.", Safe(key));
            deferred.LimitError = ex;
            return Write.OverLimit;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Writing a Homeostat change ({Change}) failed.", Safe(key));
            return Write.Pending;
        }

        // A read that starts from now on sees the store's answer; earlier ones may not. Refused: the store holds a later
        // decision about the same thing (taken elsewhere meanwhile), or already has this change (a release written twice,
        // by the caller and by a refresh). Either way the store is right: kept, like a change it took, until a read that
        // starts from now on shows what the store has, so an older read cannot make the view flap. The caller (or the
        // refresh) reports it: a later decision is logged as a warning.
        deferred.Answer(applied, _reads.NextToStart);
        return Write.Answered;
    }


    /// <summary>
    /// After a read of the store (or, with <paramref name="read"/> 0, a read that failed): writes what is still waiting
    /// (in parallel, so a slow store costs one write timeout per refresh, not one per change), and drops what a newer
    /// decision replaced or the read shows. Called by the refresh, one at a time.
    /// </summary>
    public async Task WriteDeferredAsync(ControlState state, long read)
    {
        var writes = new List<Task>();
        foreach (var (key, deferred) in _deferred)
        {
            if (deferred.Superseded(state) || deferred.State.IsVisibleIn(read))
            {
                // Replaced by a newer decision, or answered and visible in this read.
                if (_deferred.TryRemove(new KeyValuePair<string, Deferred>(key, deferred))
                    && deferred.IsSafe && !deferred.State.IsAnswered && read > 0)
                {
                    // Never answered: the store holds a later decision, as when it refuses the write.
                    ReportRefused(key, deferred, state);
                }

                continue;
            }

            if (deferred.State.NeedsWriting)
            {
                writes.Add(WriteOneAsync(key, deferred));
            }
        }

        await Task.WhenAll(writes).ConfigureAwait(false);

        async Task WriteOneAsync(string key, Deferred deferred)
        {
            var written = await TryWriteAsync(key, deferred).ConfigureAwait(false);
            if (written == Write.OverLimit && read > 0 && deferred.Limit?.Invoke(state) is { } refused)
            {
                // The state just read confirms the store's refusal (a pause deferred while the store was down, or made
                // from a view behind the store): dropped, as a change refused for a later decision is (S2); the refresh
                // rebuilds the view without it.
                if (Drop(key, deferred, state: null, read))
                {
                    _logger.LogWarning(
                        "The Homeostat store refused a change ({Change}) decided at {DecidedAt:O}: {Reason} It no longer applies on this instance.",
                        Safe(key), deferred.DecidedAt, refused);
                }

                return;
            }

            if (written != Write.Answered)
            {
                return;   // still pending (an unconfirmed limit included: the state could not be read)
            }

            if (deferred.State.Status == DeferredStatus.Refused)
            {
                // Off the refresh, which must not wait for one more read.
                _ = Task.Run(() => ReportRefusedAsync(key, deferred), CancellationToken.None);
            }
            else
            {
                _logger.LogInformation("A deferred Homeostat change ({Change}) was written to the store.", Safe(key));
            }
        }
    }

    // Under the view's gate: what a read may not show yet (deferred, or written after the read started) applies on top.
    private ControlState ApplyPending(ControlState state, long read)
    {
        foreach (var deferred in _deferred.Values)
        {
            if (!deferred.State.IsVisibleIn(read))
            {
                state = deferred.Apply(state);
            }
        }

        return state;
    }

    /// <summary>
    /// Applies a change that lets Homeostat act (a resume, a switch turned on, a claim) to the store; store failures reach
    /// the caller. Once the store took it, <paramref name="apply"/> updates this instance's view at once, and keeps
    /// applying on top of reads that may have started before the write, so the view never flaps back.
    /// </summary>
    /// <param name="key">What the change is about ("pause", "switch:{name}"): an older pending change of the same thing is
    /// held back while this one is written, and dropped once the store takes this one.</param>
    /// <param name="decidedAt">When the change was decided: a change in the safe direction decided at or after it stands.</param>
    /// <param name="change">Writes the change; <c>false</c> when the store refused it (a later decision, or another
    /// owner): then nothing changes here, and an older pending change stands.</param>
    /// <param name="apply">The same change, applied to this instance's view.</param>
    /// <param name="cancellationToken">Cancels the wait for the write.</param>
    /// <returns>Whether the store took the change.</returns>
    public async Task<bool> ChangeAsync(
        string key,
        DateTimeOffset decidedAt,
        Func<IHomeostatStore, CancellationToken, ValueTask<bool>> change,
        Func<ControlState, ControlState> apply,
        CancellationToken cancellationToken)
    {
        // A newer decision about the same thing: an older pending change must not be written after it, so it is held
        // back while this write runs. If this write fails or is refused, the older change still stands (a resume that
        // did not reach the store must not end a pause that is waiting to be written).
        _deferred.TryGetValue(key, out var older);
        older?.HoldBack();

        bool applied;
        try
        {
            applied = await SharedControl.Bounded(() => change(_store, cancellationToken), SharedControl.WriteTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            older?.Resume();
            throw;
        }

        if (!applied)
        {
            older?.Resume();
            return false;
        }

        // Written: shown here at once, and on top of any read that started before the write.
        var written = new Deferred((_, _) => ValueTask.FromResult(true), apply, static _ => false, DeferredState.WrittenAt(_reads.NextToStart)) { DecidedAt = decidedAt };
        lock (_view.Gate)
        {
            // A change in the safe direction made while this write ran (a pause during a resume) is the later decision:
            // it stays pending and shown, and reaches the store after this one. Otherwise this change is shown.
            _deferred.TryGetValue(key, out var pending);

            // A change in the safe direction decided at or after this one stays shown even once written (the store took
            // it after this write, or refused this write for it): an older resume or turn-on must not hide a newer pause
            // or turn-off until the next read. On a tie, doing less wins, as in the store (S2).
            // (One the store refused holds nothing newer than what the store has: it does not count.)
            if (pending is { IsSafe: true } && pending.State.Status != DeferredStatus.Refused && pending.DecidedAt >= decidedAt)
            {
                if (ReferenceEquals(pending, older))
                {
                    older.Resume();   // decided after this change: still to be written, after it
                }
            }
            // (A change already answered, by a concurrent call of this method, is not newer: this one is shown.)
            else if (pending is null || ReferenceEquals(pending, older) || pending.State.IsAnswered)
            {
                if (older is not null)
                {
                    _deferred.TryRemove(new KeyValuePair<string, Deferred>(key, older));
                }

                _deferred[key] = written;

                // Never read yet: the rest of the state (a pause above all) is still unknown, so it stays unknown.
                if (_view.IsKnown)
                {
                    _view.Replace(apply(_view.Current));
                }
            }
        }

        _view.Dispatch();
        return true;
    }

    private sealed class Deferred(
        Func<IHomeostatStore, CancellationToken, ValueTask<bool>> change,
        Func<ControlState, ControlState> apply,
        Func<ControlState, bool> superseded,
        DeferredState initial)
    {
        /// <summary>Writes the change; <c>false</c> when the store already holds a later decision.</summary>
        public Func<IHomeostatStore, CancellationToken, ValueTask<bool>> Change { get; } = change;

        public Func<ControlState, ControlState> Apply { get; } = apply;

        public Func<ControlState, bool> Superseded { get; } = superseded;

        private DeferredState _state = initial;   // replaced as a whole, across threads (see Move)

        /// <summary>Where the change is in its life; read once per decision, it may move right after.</summary>
        public DeferredState State => Volatile.Read(ref _state);

        /// <summary>A newer decision about the same thing is being written: not written meanwhile.</summary>
        public void HoldBack() => Move(static s => s.HoldBack());

        /// <summary>The newer decision did not reach the store, or this change is the later one: written again.</summary>
        public void Resume() => Move(static s => s.Resume());

        /// <summary>The store answered a write (see <see cref="DeferredState.Answer"/>).</summary>
        public void Answer(bool taken, long writtenBefore) => Move(s => s.Answer(taken, writtenBefore));

        // Writes, refreshes and newer decisions move the state from several threads: each move applies to the state it
        // read, or is tried again on the one that replaced it.
        private void Move(Func<DeferredState, DeferredState> transition)
        {
            var current = Volatile.Read(ref _state);
            while (true)
            {
                var next = transition(current);
                if (ReferenceEquals(next, current))
                {
                    return;
                }

                var seen = Interlocked.CompareExchange(ref _state, next, current);
                if (ReferenceEquals(seen, current))
                {
                    return;
                }

                current = seen;
            }
        }

        /// <summary>The latest write of this change, which may still run after its timeout.</summary>
        public Task<bool>? Writing { get; set; }

        /// <summary>When the change was decided (the store orders decisions by it).</summary>
        public DateTimeOffset DecidedAt { get; init; }

        /// <summary>A change in the safe direction (a pause, a switch off, a release), as opposed to one that lets Homeostat act.</summary>
        public bool IsSafe { get; init; }

        /// <summary>Describes the later decision the store shows when it refuses this change (see ChangeOrDeferAsync).</summary>
        public Func<ControlState, string?>? Later { get; init; }

        /// <summary>1 once a refusal was reported.</summary>
        public int Reported;

        /// <summary>A limit of the store that may refuse the change (see ChangeOrDeferAsync), or <c>null</c>.</summary>
        public Func<ControlState, string?>? Limit { get; init; }

        /// <summary>The store's error when it may have refused the change for its <see cref="Limit"/>.</summary>
        public volatile Exception? LimitError;
    }
}
