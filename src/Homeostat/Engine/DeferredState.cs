namespace Homeostat.Engine;

/// <summary>Where a change of the control state is in its life (see <see cref="DeferredState"/>).</summary>
internal enum DeferredStatus
{
    /// <summary>Waiting for the store: applied to this instance's view, and written at every refresh until the store answers.</summary>
    Pending,

    /// <summary>
    /// A newer decision about the same thing is being written: not written meanwhile (it must not land after the newer
    /// one), still applied. Back to <see cref="Pending"/> if the newer write fails or is refused.
    /// </summary>
    HeldBack,

    /// <summary>The store took it.</summary>
    Written,

    /// <summary>The store refused it: it holds a later decision about the same thing, or already has this one.</summary>
    Refused,
}

/// <summary>
/// The state of a change kept by <see cref="SharedControl"/> until the store shows it: what it is waiting for, and once
/// the store answered, which reads may still miss it. Immutable; the transitions are pure, so the lifecycle can be
/// checked on its own.
/// </summary>
/// <remarks>
/// <code>
///   Pending ──HoldBack──▶ HeldBack ──Resume──▶ Pending
///      │                     │
///      └──────Answer─────────┴──▶ Written / Refused   (answered: final; a later answer moves WrittenBefore, Refused stays)
/// </code>
/// A change leaves <see cref="SharedControl"/> when a read shows it (<see cref="IsVisibleIn"/>), when the store shows a
/// newer decision, or when the store refuses it for a limit: that is the dictionary's business, not this state's.
/// </remarks>
/// <param name="Status">Where the change is.</param>
/// <param name="WrittenBefore">Once answered: reads numbered from this value on include the store's answer (0 before).</param>
internal sealed record DeferredState(DeferredStatus Status, long WrittenBefore)
{
    /// <summary>A change in the safe direction, not written yet.</summary>
    public static DeferredState Pending { get; } = new(DeferredStatus.Pending, 0);

    /// <summary>A change the store has just taken (one that lets Homeostat act, written before it is kept).</summary>
    public static DeferredState WrittenAt(long writtenBefore) => new(DeferredStatus.Written, Positive(writtenBefore));

    /// <summary>Whether the store answered: it took the change or refused it.</summary>
    public bool IsAnswered => Status is DeferredStatus.Written or DeferredStatus.Refused;

    /// <summary>Whether a refresh writes it: pending, and not held back by a newer decision.</summary>
    public bool NeedsWriting => Status == DeferredStatus.Pending;

    /// <summary>
    /// Whether the read numbered <paramref name="read"/> shows the store's answer, so the change no longer needs to be
    /// applied on top of it. Never for a change the store has not answered.
    /// </summary>
    public bool IsVisibleIn(long read) => IsAnswered && read >= WrittenBefore;

    /// <summary>A newer decision about the same thing starts being written.</summary>
    public DeferredState HoldBack() => Status == DeferredStatus.Pending ? this with { Status = DeferredStatus.HeldBack } : this;

    /// <summary>The newer decision did not reach the store, or this change is the later one: to be written again.</summary>
    public DeferredState Resume() => Status == DeferredStatus.HeldBack ? this with { Status = DeferredStatus.Pending } : this;

    /// <summary>
    /// The store answered a write: <paramref name="taken"/> or refused, visible to reads numbered from
    /// <paramref name="writtenBefore"/> on. From any state: a write started before the change was held back may answer
    /// after. A refusal stays one (the store holds something newer than this change).
    /// </summary>
    public DeferredState Answer(bool taken, long writtenBefore)
        => new(Status == DeferredStatus.Refused || !taken ? DeferredStatus.Refused : DeferredStatus.Written, Positive(writtenBefore));

    private static long Positive(long writtenBefore)
        => writtenBefore > 0 ? writtenBefore : throw new ArgumentOutOfRangeException(nameof(writtenBefore), writtenBefore, "Reads are numbered from 1.");
}
