using OrcaCore.Core.Concurrency;
using Xunit;

namespace OrcaCore.Core.Tests.Concurrency;

// A finite model, not a simulation of either relational provider. One initial
// dispatch, one takeover (same or different boot), at most one redispatch.
// Each loss before/after a commit is injected at most once. A fair scheduler,
// responsive storage and clock, and a compatible replacement are assumed.
// Physical returns eventually arrive, optionally only after publication.
public sealed class InstanceOwnershipModelTests
{
    private enum Owner { First, Vacant, SameBoot, OtherBoot }
    private enum Stop { None, Cancel, Terminate }
    private enum Reply { None, LostBefore, Reloaded, LostAfter, Confirmed }
    private enum Mutation { None, OmitEpoch, OmitRecoveryWake }
    private enum Violation { None, StaleCommit, Stranded }
    private readonly record struct Grant(int Boot, int Epoch, int Version, Stop Control);

    private readonly record struct State
    {
        internal Owner Owner { get; init; }
        internal Stop Stop { get; init; }
        internal int Clock { get; init; }
        internal bool RecoveryWake { get; init; }
        internal bool FirstReturned { get; init; }
        internal bool Redispatched { get; init; }
        internal bool SecondReturned { get; init; }
        internal bool Signalled { get; init; }
        internal Reply Reply { get; init; }
        internal InstanceDecision? Final { get; init; }
        internal bool Published { get; init; }
        internal int Version => Final.HasValue ? 1 : 0;
        internal Grant Grant => new(Owner == Owner.OtherBoot ? 2 : 1,
            Owner == Owner.First ? 1 : 2, Version, Stop);
        internal bool PhysicalWork => !FirstReturned || (Redispatched && !SecondReturned);

        // Every modeled edge is strictly increasing. Thus a reachable
        // nonterminal state without a successor is a progress counterexample.
        internal int Rank => (int)Owner + (int)Stop + Clock + (int)Reply + Version +
            (FirstReturned ? 1 : 0) + (Redispatched ? 1 : 0) + (SecondReturned ? 1 : 0) +
            (Signalled ? 1 : 0) + (Published ? 1 : 0);
    }

    private readonly record struct Edge(State Next, bool UsedFirstResult = false);

    private static IEnumerable<Edge> Moves(State state, Mutation mutation, bool lateReturnsOnly)
    {
        if (!lateReturnsOnly || state.Published)
        {
            if (!state.FirstReturned) yield return new(state with { FirstReturned = true });
            if (state.Redispatched && !state.SecondReturned) yield return new(state with { SecondReturned = true });
        }

        if (state.Published) yield break;
        if (state.Owner == Owner.First)
            yield return new(state with { Owner = Owner.Vacant, RecoveryWake = mutation != Mutation.OmitRecoveryWake });
        if (state.Owner == Owner.Vacant)
        {
            if (state.RecoveryWake)
            {
                yield return new(state with { Owner = Owner.SameBoot });
                yield return new(state with { Owner = Owner.OtherBoot });
            }
            yield break;
        }

        if (state.Reply == Reply.LostAfter)
        {
            // Recovery reads the already committed result. Never dispatch again
            // just because the original caller failed to receive its answer.
            yield return new(state with { Reply = Reply.Confirmed });
            yield break;
        }
        if (state.Final is not null)
        {
            yield return new(state with { Published = true, RecoveryWake = false });
            yield break;
        }

        if (state.Clock < 2) yield return new(state with { Clock = state.Clock + 1 });
        if (state.Stop == Stop.None) yield return new(state with { Stop = Stop.Cancel });
        if (state.Stop != Stop.Terminate) yield return new(state with { Stop = Stop.Terminate });
        if (state.Reply == Reply.LostBefore)
        {
            yield return new(state with { Reply = Reply.Reloaded });
            yield break;
        }

        var selected = InstanceDecisionOrder.Elect(false, state.Clock >= 2, state.Stop == Stop.Terminate,
            state.Stop == Stop.Cancel, state.Clock >= 1);
        if (selected == InstanceDecision.Cancel && state.PhysicalWork)
        {
            if (!state.Signalled) yield return new(state with { Signalled = true });
            yield break;
        }
        if (selected == InstanceDecision.Result)
        {
            if (state.Owner != Owner.First && !state.Redispatched)
                yield return new(state with { Redispatched = true });
            var grant = state.Grant;
            var original = new Grant(1, 1, 0, Stop.None);
            if (mutation == Mutation.OmitEpoch) original = original with { Epoch = grant.Epoch };
            if (state.FirstReturned && original == grant)
                foreach (var edge in Commit(state, selected, first: true)) yield return edge;
            if (!state.SecondReturned) yield break;
        }
        foreach (var edge in Commit(state, selected, first: false)) yield return edge;
    }

    private static IEnumerable<Edge> Commit(State state, InstanceDecision selected, bool first)
    {
        if (state.Reply == Reply.None)
            yield return new(state with { Reply = Reply.LostBefore });
        var recorded = state with { Final = selected };
        yield return new(recorded with { Reply = Reply.LostAfter }, first);
        yield return new(recorded with { Reply = Reply.Confirmed }, first);
    }

    private static Violation Explore(Mutation mutation, bool lateReturnsOnly)
    {
        var start = new State { RecoveryWake = true };
        var pending = new Queue<State>();
        var seen = new HashSet<State> { start };
        pending.Enqueue(start);
        int transitions = 0, unknown = 0, escalations = 0, late = 0, replacements = 0;
        while (pending.TryDequeue(out var state))
        {
            var advanced = false;
            foreach (var edge in Moves(state, mutation, lateReturnsOnly))
            {
                var next = edge.Next;
                ++transitions;
                advanced = true;
                Assert.True(next.Rank > state.Rank);
                if (edge.UsedFirstResult && state.Owner != Owner.First)
                {
                    // Isolate epoch: same boot, control, version and operation.
                    Assert.Equal(Owner.SameBoot, state.Owner);
                    Assert.Equal(new Grant(1, 2, 0, Stop.None), state.Grant);
                    return Violation.StaleCommit;
                }
                if (!next.Published && next.Owner == Owner.Vacant && !next.RecoveryWake)
                    return Violation.Stranded;
                if (state.Final.HasValue)
                {
                    Assert.Equal(state.Final, next.Final);
                    Assert.Equal(state.Redispatched, next.Redispatched);
                }
                if (next.Published) Assert.Equal(Reply.Confirmed, next.Reply);
                if (state.Reply == Reply.LostAfter && next.Reply == Reply.Confirmed) unknown++;
                if (state.Owner == Owner.Vacant && next.Owner == Owner.OtherBoot) replacements++;
                if (state.Published && state.PhysicalWork && !next.PhysicalWork) late++;
                if (state.Signalled && next.Final == InstanceDecision.WorkflowTimeout) escalations++;
                if (!state.Final.HasValue && next.Final is { } selected)
                {
                    var expected = state.Clock >= 2 ? InstanceDecision.WorkflowTimeout
                        : state.Stop == Stop.Terminate ? InstanceDecision.Terminate
                        : state.Stop == Stop.Cancel ? InstanceDecision.Cancel
                        : state.Clock == 1 ? InstanceDecision.StepTimeout : InstanceDecision.Result;
                    Assert.Equal(expected, selected);
                    if (selected == InstanceDecision.Cancel) Assert.False(state.PhysicalWork);
                }
                if (seen.Add(next)) pending.Enqueue(next);
            }
            Assert.Equal(state.Published && !state.PhysicalWork, !advanced);
        }

        Assert.True(unknown > 0 && replacements > 0 && late > 0 && escalations > 0);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Explored {seen.Count} states, {transitions} transitions, {unknown} lost acknowledgements, {late} late returns.");
        return Violation.None;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-652")]
    public void EveryFairExecutionPreservesTheWinnerAndCanSettle(bool lateReturnsOnly) =>
        Assert.Equal(Violation.None, Explore(Mutation.None, lateReturnsOnly));

    [Fact]
    [Trait("AC", "AC-652")]
    public void RemovingOnlyTheEpochCheckAdmitsAnOldEqualVersionResult() =>
        Assert.Equal(Violation.StaleCommit, Explore(Mutation.OmitEpoch, false));

    [Fact]
    [Trait("AC", "AC-652")]
    public void DroppingOnlyTheRecoveryWakeStrandsUnpublishedWork() =>
        Assert.Equal(Violation.Stranded, Explore(Mutation.OmitRecoveryWake, false));
}
