#if ORCACORE_CORE_LIFECYCLE_TESTS
using OrcaCore.Core.Lifecycle;
#else
using OrcaCore.Abstractions.Providers.Lifecycle;
#endif
using System.Collections.Immutable;
using System.Reflection;
using Xunit;

namespace OrcaCore.Lifecycle.Tests;

/// <summary>
/// One set of vectors for both builds of the evaluator. This project checks the Provider.Abstractions build.
/// OrcaCore.Core.Tests links this file and checks the Core build.
/// </summary>
public sealed class TransitionTableTests
{
    private enum Phase { Open, Held, Closed }
    private enum Signal { Settle, Renew }
    private enum Why { Done, Kept, Missing, Foreign, Repeated }
    private enum Sparse { First = 2, Last = 63 }
    private enum Negative { Below = -1, Zero }
    private enum TooLarge { Zero, Above = 64 }
    private enum Empty;
    private enum Small : byte { Zero }
    private enum Wide : long { Zero }
    private readonly record struct Facts(int Proof);

    private static readonly int[] Outside = [int.MinValue, -1, 3, 64, int.MaxValue];

    [Fact]
    public void EvaluatorComesFromTheExpectedAssembly()
    {
#if ORCACORE_CORE_LIFECYCLE_TESTS
        const string expected = "OrcaCore.Core";
#else
        const string expected = "OrcaCore.Provider.Abstractions";
#endif
        var type = typeof(TransitionTable<Phase, Signal, Facts, Why>);
        Assert.Equal(expected, type.Assembly.GetName().Name);
        Assert.DoesNotContain(type.Assembly.GetExportedTypes(), exported => exported.Namespace == type.Namespace &&
            exported.Name.StartsWith("Transition", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0, (int)TransitionDisposition.Revalidate, null, (int)Why.Missing)]
    [InlineData(1, (int)TransitionDisposition.Apply, (int)Phase.Closed, (int)Why.Done)]
    [InlineData(2, (int)TransitionDisposition.Reject, null, (int)Why.Foreign)]
    [InlineData(3, (int)TransitionDisposition.AlreadySatisfied, null, (int)Why.Repeated)]
    [InlineData(4, (int)TransitionDisposition.NoRule, null, null)]
    public void EachGuard_SelectsItsOwnOutcome(int proof, int disposition, int? target, int? reason)
    {
        foreach (var table in new[] { Guarded(), Guarded(reverse: true) })
        {
            var decision = table.Decide(Phase.Held, Signal.Settle, new(proof));
            Assert.Equal((TransitionDisposition)disposition, decision.Disposition);
            Assert.Equal((Phase?)target, decision.Target);
            Assert.Equal((Why?)reason, decision.Reason);
            Assert.Equal(disposition == (int)TransitionDisposition.Apply, decision.IsPermitted);
            for (var repeat = 0; repeat < 3; repeat++)
            {
                Assert.Equal(decision, table.Decide(Phase.Held, Signal.Settle, new(proof)));
                Assert.Equal(decision.IsPermitted, table.CanTransition(Phase.Held, Signal.Settle, new(proof)));
            }
        }
    }

    [Fact]
    public void LoneGuardedRule_StillRunsItsGuard()
    {
        var table = Build(false, rules => rules.PermitIf(Signal.Settle, Phase.Closed, "matched", static facts => facts.Proof == 1, Why.Done));
        AssertRefused(TransitionDisposition.NoRule, table.Decide(Phase.Open, Signal.Settle, new(0)));
        Assert.Equal(Phase.Closed, table.Decide(Phase.Open, Signal.Settle, new(1)).Target);
    }

    [Fact]
    public void UnknownInputAndMissingRule_AreDifferentRefusals()
    {
        var table = Guarded();
        AssertRefused(TransitionDisposition.NoRule, table.Decide(Phase.Closed, Signal.Settle, new(1)));
        AssertRefused(TransitionDisposition.NoRule, table.Decide(Phase.Held, Signal.Renew, new(1)));
        foreach (var value in Outside)
        {
            AssertRefused(TransitionDisposition.UnknownInput, table.Decide((Phase)value, Signal.Settle, new(1)));
            AssertRefused(TransitionDisposition.UnknownInput, table.Decide(Phase.Held, (Signal)value, new(1)));
            Assert.False(table.CanTransition((Phase)value, Signal.Settle, new(1)));
        }
    }

    [Fact]
    public void DefaultDecision_GrantsNothing() => AssertRefused(TransitionDisposition.None, default(TransitionDecision<Phase, Why>));

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OverlappingGuards_ConflictEvenWithOneTarget(bool sameTarget, bool reverse)
    {
        var table = Overlapping(sameTarget ? Phase.Closed : Phase.Held, reverse);
        AssertRefused(TransitionDisposition.Conflict, table.Decide(Phase.Open, Signal.Settle, new(5)));
        Assert.False(table.CanTransition(Phase.Open, Signal.Settle, new(5)));
        Assert.Equal(Phase.Closed, table.Decide(Phase.Open, Signal.Settle, new(20)).Target);
        Assert.Equal(sameTarget ? Phase.Closed : Phase.Held, table.Decide(Phase.Open, Signal.Settle, new(-5)).Target);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GuardFailure_IsNeverHiddenByAnotherMatch(bool reverse)
    {
        var table = Build(reverse,
            rules => rules.PermitIf(Signal.Settle, Phase.Closed, "a", static _ => true, Why.Done),
            rules => rules.PermitIf(Signal.Settle, Phase.Closed, "b", static _ => true, Why.Done),
            rules => rules.PermitIf(Signal.Settle, Phase.Closed, "c", static _ => throw new DivideByZeroException(), Why.Done));
        Assert.Throws<DivideByZeroException>(() => table.Decide(Phase.Open, Signal.Settle, default));
        Assert.Throws<DivideByZeroException>(() => table.CanTransition(Phase.Open, Signal.Settle, default));
    }

    [Fact]
    public void LoneGuardFailure_IsNotReportedAsNoRule()
    {
        var table = Build(false,
            rules => rules.PermitIf(Signal.Settle, Phase.Closed, "a", static _ => throw new DivideByZeroException(), Why.Done));
        Assert.Throws<DivideByZeroException>(() => table.Decide(Phase.Open, Signal.Settle, default));
        Assert.Throws<DivideByZeroException>(() => table.CanTransition(Phase.Open, Signal.Settle, default));
    }

    [Fact]
    public void Freeze_RejectsDuplicateAndMixedDeclarations()
    {
        Assert.Throws<InvalidOperationException>(() => Build(false,
            rules => rules.Permit(Signal.Settle, Phase.Closed, Why.Done),
            rules => rules.Permit(Signal.Settle, Phase.Closed, Why.Done)));
        foreach (var reverse in new[] { false, true })
        {
            Assert.Throws<InvalidOperationException>(() => Build(reverse,
                rules => rules.Permit(Signal.Settle, Phase.Closed, Why.Done),
                rules => rules.PermitIf(Signal.Settle, Phase.Closed, "named", static _ => false, Why.Done)));
            Assert.Throws<InvalidOperationException>(() => Build(reverse,
                rules => rules.PermitIf(Signal.Settle, Phase.Closed, "named", static facts => facts.Proof == 1, Why.Done),
                rules => rules.RejectIf(Signal.Settle, "named", static facts => facts.Proof == 2, Why.Foreign)));
        }

        // The same name for another trigger is a different rule.
        Build(false,
            rules => rules.PermitIf(Signal.Settle, Phase.Closed, "named", static _ => true, Why.Done),
            rules => rules.PermitIf(Signal.Renew, Phase.Held, "named", static _ => true, Why.Kept));
    }

    [Fact]
    public void Freeze_RequiresDeclaredValuesAndNamedGuards()
    {
        foreach (var value in Outside)
        {
            Assert.Throws<ArgumentException>(() => Build(false, rules => rules.Permit((Signal)value, Phase.Closed, Why.Done)));
            Assert.Throws<ArgumentException>(() => Build(false, rules => rules.Permit(Signal.Settle, (Phase)value, Why.Done)));
            Assert.Throws<ArgumentException>(() => Build(false,
                rules => rules.PermitIf(Signal.Settle, (Phase)value, "named", static _ => false, Why.Done)));
            var table = TransitionTable<Phase, Signal, Facts, Why>.Create();
            table.Configure((Phase)value).Permit(Signal.Settle, Phase.Closed, Why.Done);
            Assert.Throws<ArgumentException>(table.Freeze);
        }

        Assert.Throws<ArgumentException>(() => Build(false, rules => rules.Permit(Signal.Settle, Phase.Closed, (Why)99)));
        Assert.Throws<ArgumentException>(() => Build(false, rules => rules.RejectIf(Signal.Settle, " ", static _ => true, Why.Foreign)));
        Assert.Throws<ArgumentNullException>(() => Build(false, rules => rules.RejectIf(Signal.Settle, "named", null!, Why.Foreign)));
    }

    [Theory]
    [InlineData(TransitionDisposition.Apply, null, null, false)]
    [InlineData(TransitionDisposition.Reject, 2, null, false)]
    [InlineData(TransitionDisposition.None, null, null, false)]
    [InlineData(TransitionDisposition.Conflict, null, null, false)]
    [InlineData((TransitionDisposition)8, null, null, false)]
    [InlineData(TransitionDisposition.Apply, 2, "named", false)]
    [InlineData(TransitionDisposition.Apply, 2, null, true)]
    public void Freeze_RefusesIncompleteRules(object disposition, int? target, string? name, bool guarded)
    {
        var builder = TransitionTable<Phase, Signal, Facts, Why>.Create();
        builder.Add(new(Phase.Open, Signal.Settle, name, (TransitionDisposition)disposition, (Phase?)target, Why.Done),
            guarded ? static _ => true : null);
        Assert.Throws<ArgumentException>(builder.Freeze);
    }

    [Fact]
    public void SparseDomain_TreatsGapsAsUnknownInput()
    {
        var builder = TransitionTable<Sparse, Sparse, NoFacts, Sparse>.Create();
        builder.Configure(Sparse.First).Permit(Sparse.Last, Sparse.Last, Sparse.First);
        var table = builder.Freeze();
        Assert.Equal(Sparse.Last, table.Decide(Sparse.First, Sparse.Last, default).Target);
        Assert.Equal(TransitionDisposition.NoRule, table.Decide(Sparse.Last, Sparse.First, default).Disposition);
        foreach (var gap in new[] { -1, 0, 1, 3, 62, 64, 65 })
        {
            Assert.Equal(TransitionDisposition.UnknownInput, table.Decide((Sparse)gap, Sparse.Last, default).Disposition);
            Assert.Equal(TransitionDisposition.UnknownInput, table.Decide(Sparse.First, (Sparse)gap, default).Disposition);
        }

        foreach (var gap in new[] { -1, 0, 3, 64 })
        {
            var invalid = TransitionTable<Sparse, Sparse, NoFacts, Sparse>.Create();
            invalid.Configure(Sparse.First).Permit(Sparse.Last, (Sparse)gap, Sparse.First);
            Assert.Throws<ArgumentException>(invalid.Freeze);
        }
    }

    [Fact]
    public void UnsupportedDomains_AreRefusedBeforeUse()
    {
        AssertUnsupported<Negative>();
        AssertUnsupported<TooLarge>();
        AssertUnsupported<Empty>();
        AssertUnsupported<Small>();
        AssertUnsupported<Wide>();
    }

    [Fact]
    public void Inspection_IsOrderedStableAndRunsNoGuard()
    {
        var calls = 0;
        bool Count(Facts _) { calls++; return true; }
        ImmutableArray<TransitionRule<Phase, Signal, Why>>[] views = [.. new[] { false, true }.Select(reverse => Build(reverse,
            rules => rules.RejectIf(Signal.Settle, "b", Count, Why.Foreign),
            rules => rules.PermitIf(Signal.Settle, Phase.Closed, "a", Count, Why.Done),
            rules => rules.Permit(Signal.Renew, Phase.Held, Why.Kept)).Rules)];
        Assert.Equal(
            [
                new(Phase.Open, Signal.Settle, "a", TransitionDisposition.Apply, Phase.Closed, Why.Done),
                new(Phase.Open, Signal.Settle, "b", TransitionDisposition.Reject, null, Why.Foreign),
                new(Phase.Open, Signal.Renew, null, TransitionDisposition.Apply, Phase.Held, Why.Kept)
            ], views[0]);
        Assert.Equal(views[0], views[1]);
        Assert.Equal(0, calls);
        Assert.DoesNotContain(typeof(TransitionRule<Phase, Signal, Why>).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public),
            field => typeof(Delegate).IsAssignableFrom(field.FieldType));
    }

    [Fact]
    public void LaterDeclarations_CannotChangeAFrozenTable()
    {
        var builder = TransitionTable<Phase, Signal, Facts, Why>.Create();
        var open = builder.Configure(Phase.Open).Permit(Signal.Settle, Phase.Closed, Why.Done);
        var table = builder.Freeze();
        var before = table.Rules;
        open.Permit(Signal.Renew, Phase.Held, Why.Kept);
        open.PermitIf(Signal.Settle, Phase.Held, "late", static _ => true, Why.Kept);
        Assert.Equal(before, table.Rules);
        Assert.Equal(TransitionDisposition.NoRule, table.Decide(Phase.Open, Signal.Renew, default).Disposition);
        Assert.Equal(Phase.Closed, table.Decide(Phase.Open, Signal.Settle, default).Target);
    }

    [Fact]
    public void ConcurrentReaders_DoNotAffectEachOther()
    {
        var table = Guarded();
        TransitionDisposition[] expected = [TransitionDisposition.Revalidate, TransitionDisposition.Apply, TransitionDisposition.Reject,
            TransitionDisposition.AlreadySatisfied, TransitionDisposition.NoRule];
        using var start = new Barrier(4);
        var wrong = 0;
        var readers = Enumerable.Range(0, 4).Select(reader => new Thread(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < 20_000; i++)
            {
                var proof = (i + reader) % expected.Length;
                if (table.Decide(Phase.Held, Signal.Settle, new(proof)).Disposition != expected[proof]) Interlocked.Increment(ref wrong);
            }
        })).ToArray();
        foreach (var reader in readers) reader.Start();
        foreach (var reader in readers) reader.Join();
        Assert.Equal(0, wrong);
    }

    private static TransitionTable<Phase, Signal, Facts, Why> Guarded(bool reverse = false)
    {
        Action<TransitionTable<Phase, Signal, Facts, Why>.StateRules>[] rules =
        [
            held => held.PermitIf(Signal.Settle, Phase.Closed, "matched", static facts => facts.Proof == 1, Why.Done),
            held => held.RevalidateIf(Signal.Settle, "missing", static facts => facts.Proof == 0, Why.Missing),
            held => held.RejectIf(Signal.Settle, "foreign", static facts => facts.Proof == 2, Why.Foreign),
            held => held.AlreadySatisfiedIf(Signal.Settle, "repeated", static facts => facts.Proof == 3, Why.Repeated)
        ];
        return Build(Phase.Held, reverse, rules);
    }

    private static TransitionTable<Phase, Signal, Facts, Why> Overlapping(Phase second, bool reverse) => Build(Phase.Open, reverse,
        rules => rules.PermitIf(Signal.Settle, Phase.Closed, "above", static facts => facts.Proof > 0, Why.Done),
        rules => rules.PermitIf(Signal.Settle, second, "below", static facts => facts.Proof < 10, Why.Done));

    private static TransitionTable<Phase, Signal, Facts, Why> Build(bool reverse,
        params Action<TransitionTable<Phase, Signal, Facts, Why>.StateRules>[] rules) => Build(Phase.Open, reverse, rules);

    private static TransitionTable<Phase, Signal, Facts, Why> Build(Phase from, bool reverse,
        params Action<TransitionTable<Phase, Signal, Facts, Why>.StateRules>[] rules)
    {
        var builder = TransitionTable<Phase, Signal, Facts, Why>.Create();
        var state = builder.Configure(from);
        foreach (var rule in reverse ? rules.AsEnumerable().Reverse() : rules) rule(state);
        return builder.Freeze();
    }

    private static void AssertRefused(TransitionDisposition expected, TransitionDecision<Phase, Why> decision)
    {
        Assert.Equal(expected, decision.Disposition);
        Assert.False(decision.IsPermitted);
        Assert.Null(decision.Target);
        Assert.Null(decision.Reason);
    }

    private static void AssertUnsupported<TEnum>() where TEnum : struct, Enum
    {
        Assert.Throws<NotSupportedException>(() => TransitionTable<TEnum, Signal, NoFacts, Why>.Create().Freeze());
        Assert.Throws<NotSupportedException>(() => TransitionTable<Phase, TEnum, NoFacts, Why>.Create().Freeze());
    }
}
