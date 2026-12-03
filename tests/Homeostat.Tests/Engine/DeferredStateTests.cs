using FsCheck;
using FsCheck.Fluent;
using Homeostat.Engine;

namespace Homeostat.Tests;

/// <summary>
/// The lifecycle of a change kept by the shared control state until the store shows it (<see cref="DeferredState"/>),
/// checked with FsCheck against hundreds of generated sequences of events: its invariants, and that it decides exactly
/// as the three flags it replaced did (a written-before read number, "withdrawn" and "refused").
/// </summary>
public class DeferredStateTests
{
    private static readonly Config Runs = Config.QuickThrowOnFailure.WithMaxTest(500);

    private abstract record Event;

    private sealed record HoldBack : Event;

    private sealed record Resume : Event;

    private sealed record Answer(bool Taken, long WrittenBefore) : Event;

    private static readonly Gen<Event> Events = Gen.OneOf(
        Gen.Constant<Event>(new HoldBack()),
        Gen.Constant<Event>(new Resume()),
        from taken in Gen.Elements(true, false)
        from before in Gen.Choose(1, 50)
        select (Event)new Answer(taken, before));

    // How the change starts: pending (a change in the safe direction), or written at once (one that lets Homeostat act).
    private static readonly Arbitrary<(long? WrittenAt, List<Event> Events)> Histories =
        (from writtenAt in Gen.OneOf(Gen.Constant<long?>(null), Gen.Choose(1, 50).Select(b => (long?)b))
         from events in Gen.ListOf(Events)
         select (writtenAt, events.ToList())).ToArbitrary();

    private static DeferredState Start(long? writtenAt) => writtenAt is { } b ? DeferredState.WrittenAt(b) : DeferredState.Pending;

    private static DeferredState Apply(DeferredState state, Event e) => e switch
    {
        HoldBack => state.HoldBack(),
        Resume => state.Resume(),
        Answer a => state.Answer(a.Taken, a.WrittenBefore),
        _ => throw new ArgumentOutOfRangeException(nameof(e)),
    };

    /// <summary>The three flags the state replaced, updated as SharedControl did before.</summary>
    private sealed record Flags(long? WrittenBefore, bool Withdrawn, bool Refused)
    {
        public static Flags Start(long? writtenAt) => new(writtenAt, false, false);

        public Flags Apply(Event e) => e switch
        {
            HoldBack => this with { Withdrawn = true },
            Resume => this with { Withdrawn = false },
            Answer a => this with { Refused = Refused || !a.Taken, WrittenBefore = a.WrittenBefore },
            _ => throw new ArgumentOutOfRangeException(nameof(e)),
        };

        public bool NeedsWriting => WrittenBefore is null && !Withdrawn;

        public bool AppliesOnTopOf(long read) => WrittenBefore is not { } before || read < before;
    }

    [Fact]
    public void The_state_decides_exactly_as_the_flags_it_replaced()
        => Check.One(Runs, Prop.ForAll(Histories, h =>
        {
            var state = Start(h.WrittenAt);
            var flags = Flags.Start(h.WrittenAt);
            if (!SameDecisions(state, flags))
            {
                return false;
            }

            foreach (var e in h.Events)
            {
                state = Apply(state, e);
                flags = flags.Apply(e);
                if (!SameDecisions(state, flags))
                {
                    return false;
                }
            }

            return true;

            // Every decision SharedControl takes from the state.
            static bool SameDecisions(DeferredState state, Flags flags)
                => state.NeedsWriting == flags.NeedsWriting
                    && state.IsAnswered == flags.WrittenBefore.HasValue
                    && (state.Status == DeferredStatus.Refused) == flags.Refused
                    && Enumerable.Range(0, 60).All(read => state.IsVisibleIn(read) != flags.AppliesOnTopOf(read));
        }));

    [Fact]
    public void Once_the_store_answered_the_change_is_never_written_again_and_a_refusal_stays_one()
        => Check.One(Runs, Prop.ForAll(Histories, h =>
        {
            var state = Start(h.WrittenAt);
            foreach (var e in h.Events)
            {
                var next = Apply(state, e);
                if (state.IsAnswered && (!next.IsAnswered || next.NeedsWriting)
                    || state.Status == DeferredStatus.Refused && next.Status != DeferredStatus.Refused)
                {
                    return false;
                }

                state = next;
            }

            return true;
        }));

    [Fact]
    public void A_change_the_store_has_not_answered_applies_on_top_of_every_read_and_an_answer_once_visible_stays_visible()
        => Check.One(Runs, Prop.ForAll(Histories, h =>
        {
            var state = h.Events.Aggregate(Start(h.WrittenAt), Apply);
            var visible = Enumerable.Range(0, 60).Select(read => state.IsVisibleIn(read)).ToArray();
            return state.IsAnswered
                ? visible.SkipWhile(v => !v).All(v => v) && visible[(int)state.WrittenBefore] && !visible[(int)state.WrittenBefore - 1]
                : visible.All(v => !v);
        }));

    [Fact]
    public void Only_a_pending_change_is_written_and_holding_it_back_is_undone_by_resuming()
        => Check.One(Runs, Prop.ForAll(Histories, h =>
        {
            var state = h.Events.Aggregate(Start(h.WrittenAt), Apply);
            var heldBack = state.HoldBack();
            return state.NeedsWriting == (state.Status == DeferredStatus.Pending)
                && !heldBack.NeedsWriting
                && (state.Status != DeferredStatus.Pending || heldBack.Resume() == state)
                && (state.Status == DeferredStatus.Pending || ReferenceEquals(heldBack, state) || state.Status == DeferredStatus.HeldBack);
        }));

    [Fact]
    public void Reads_are_numbered_from_one()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DeferredState.Pending.Answer(taken: true, writtenBefore: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => DeferredState.WrittenAt(0));
    }
}
