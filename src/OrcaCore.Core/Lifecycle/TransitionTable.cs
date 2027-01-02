using System.Collections.Immutable;
using System.Runtime.CompilerServices;

// One maintained source, compiled into two assemblies. Durable sees both, so each build
// has its own namespace. Never pass these types between assemblies.
#if ORCACORE_PROVIDER_LIFECYCLE
namespace OrcaCore.Abstractions.Providers.Lifecycle;
#else
namespace OrcaCore.Core.Lifecycle;
#endif

internal enum TransitionDisposition
{
    /// <summary>The default value. The evaluator never returns it.</summary>
    None,

    /// <summary>The state or trigger is not a declared enum member.</summary>
    UnknownInput,

    /// <summary>The inputs are valid, but no rule matches them.</summary>
    NoRule,

    /// <summary>More than one guarded rule matches the same facts.</summary>
    Conflict,

    // A declared rule produced every value from here on, so its reason is available.
    Reject,
    AlreadySatisfied,
    Revalidate,
    Apply
}

/// <summary>The answer for one state, trigger and set of facts. It grants no authority to apply it.</summary>
internal readonly record struct TransitionDecision<TState, TReason>
    where TState : struct, Enum
    where TReason : struct, Enum
{
    private readonly TState target;
    private readonly TReason reason;

    internal TransitionDecision(TransitionDisposition disposition, TState target = default, TReason reason = default)
    {
        Disposition = disposition;
        this.target = target;
        this.reason = reason;
    }

    internal TransitionDisposition Disposition { get; }

    /// <summary>Present only when the transition is permitted.</summary>
    internal TState? Target => IsPermitted ? target : null;

    /// <summary>The declared reason. Absent when no single rule matched.</summary>
    internal TReason? Reason => Disposition >= TransitionDisposition.Reject ? reason : null;

    internal bool IsPermitted => Disposition == TransitionDisposition.Apply;
}

/// <summary>Read-only description of one declared rule. It holds no guard delegate.</summary>
internal readonly record struct TransitionRule<TState, TTrigger, TReason>(
    TState From, TTrigger Trigger, string? Guard, TransitionDisposition Disposition, TState? Target, TReason Reason)
    where TState : struct, Enum
    where TTrigger : struct, Enum
    where TReason : struct, Enum;

/// <summary>For lifecycles whose rules depend only on state and trigger.</summary>
internal readonly record struct NoFacts;

/// <summary>
/// Immutable rules of one lifecycle (CR-082). Evaluation has no effects, so concurrent callers can share it.
/// The caller resolves domain precedence first. Overlapping guards are a conflict, never first match wins.
/// </summary>
internal sealed class TransitionTable<TState, TTrigger, TFacts, TReason>
    where TState : struct, Enum
    where TTrigger : struct, Enum
    where TFacts : struct
    where TReason : struct, Enum
{
    private const int MaximumValues = 64;

    // A null bucket is a gap in an enum. An empty bucket is a valid pair without a rule.
    private readonly Entry[]?[] buckets;
    private readonly int states;
    private readonly int triggers;

    private TransitionTable(Entry[] entries)
    {
        states = Size<TState>();
        triggers = Size<TTrigger>();
        buckets = new Entry[states * triggers][];
        foreach (var state in Enum.GetValues<TState>())
        foreach (var trigger in Enum.GetValues<TTrigger>())
            buckets[Index(state, trigger)] = [];

        foreach (var entry in entries)
        {
            var rule = entry.Rule;
            RequireDefined(rule.From);
            RequireDefined(rule.Trigger);
            RequireDefined(rule.Reason);
            if (rule.Target is { } target) RequireDefined(target);
            if (rule.Disposition is < TransitionDisposition.Reject or > TransitionDisposition.Apply ||
                rule.Target.HasValue != (rule.Disposition == TransitionDisposition.Apply) ||
                (rule.Guard is null) != (entry.Guard is null))
                throw new ArgumentException($"The rule for {rule.From} and {rule.Trigger} is incomplete.");

            ref var bucket = ref buckets[Index(rule.From, rule.Trigger)];
            foreach (var other in bucket!)
            {
                if (entry.Guard is null || other.Guard is null)
                    throw new InvalidOperationException($"{rule.From} and {rule.Trigger} mix an unconditional rule with another rule.");
                if (rule.Guard == other.Rule.Guard)
                    throw new InvalidOperationException($"{rule.From} and {rule.Trigger} declare the guard '{rule.Guard}' twice.");
            }

            bucket = [.. bucket, entry];
        }

        // Sort by guard name so declaration order cannot matter.
        foreach (var bucket in buckets)
            if (bucket is not null) Array.Sort(bucket, static (left, right) => string.CompareOrdinal(left.Rule.Guard, right.Rule.Guard));

        Rules = [.. buckets.Where(bucket => bucket is not null).SelectMany(bucket => bucket!).Select(entry => entry.Rule)];
    }

    /// <summary>Every rule, ordered by state, trigger and guard name.</summary>
    internal ImmutableArray<TransitionRule<TState, TTrigger, TReason>> Rules { get; }

    internal static Builder Create() => new();

    internal bool CanTransition(TState from, TTrigger trigger, TFacts facts) => Decide(from, trigger, facts).IsPermitted;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal TransitionDecision<TState, TReason> Decide(TState from, TTrigger trigger, TFacts facts)
    {
        // Negative values become large unsigned values and fail the same bounds check.
        int state = Unsafe.BitCast<TState, int>(from), signal = Unsafe.BitCast<TTrigger, int>(trigger);
        if ((uint)state >= (uint)states || (uint)signal >= (uint)triggers ||
            buckets[(state * triggers) + signal] is not { } bucket)
            return new(TransitionDisposition.UnknownInput);
        if (bucket.Length != 1) return Match(bucket, facts);
        var entry = bucket[0];
        return entry.Guard is null || entry.Guard(facts) ? entry.Decision : new(TransitionDisposition.NoRule);
    }

    private static TransitionDecision<TState, TReason> Match(Entry[] bucket, TFacts facts)
    {
        // Run every guard, so that neither the result nor a guard failure depends on order.
        var matches = 0;
        var decision = new TransitionDecision<TState, TReason>(TransitionDisposition.NoRule);
        foreach (var entry in bucket)
        {
            if (!entry.Guard!(facts)) continue;
            matches++;
            decision = entry.Decision;
        }

        return matches > 1 ? new(TransitionDisposition.Conflict) : decision;
    }

    private int Index(TState state, TTrigger trigger) =>
        (Unsafe.BitCast<TState, int>(state) * triggers) + Unsafe.BitCast<TTrigger, int>(trigger);

    private static int Size<TEnum>() where TEnum : struct, Enum
    {
        // The index suits small enums. Refuse other shapes instead of allocating for them.
        if (Enum.GetUnderlyingType(typeof(TEnum)) == typeof(int))
        {
            var values = Enum.GetValues<TEnum>().Select(value => Unsafe.BitCast<TEnum, int>(value)).ToArray();
            if (values.Length > 0 && values.Min() >= 0 && values.Max() < MaximumValues) return values.Max() + 1;
        }

        throw new NotSupportedException(
            $"{typeof(TEnum).Name} must be an int enum with values from 0 to {MaximumValues - 1}.");
    }

    private static void RequireDefined<TEnum>(TEnum value) where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value)) throw new ArgumentException($"{value} is not a declared {typeof(TEnum).Name}.");
    }

    private sealed class Entry(TransitionRule<TState, TTrigger, TReason> rule, Func<TFacts, bool>? guard)
    {
        internal readonly TransitionRule<TState, TTrigger, TReason> Rule = rule;
        internal readonly Func<TFacts, bool>? Guard = guard;
        internal readonly TransitionDecision<TState, TReason> Decision =
            new(rule.Disposition, rule.Target.GetValueOrDefault(), rule.Reason);
    }

    /// <summary>Collects declarations. Use static guards that read only their facts.</summary>
    internal sealed class Builder
    {
        private readonly List<Entry> entries = [];

        internal StateRules Configure(TState from) => new(this, from);

        /// <summary>Validates the declarations and copies them. Later declarations cannot change the result.</summary>
        internal TransitionTable<TState, TTrigger, TFacts, TReason> Freeze() => new([.. entries]);

        internal void Add(TransitionRule<TState, TTrigger, TReason> rule, Func<TFacts, bool>? guard) =>
            entries.Add(new(rule, guard));
    }

    internal sealed class StateRules(Builder builder, TState from)
    {
        internal StateRules Permit(TTrigger trigger, TState target, TReason reason)
        {
            builder.Add(new(from, trigger, null, TransitionDisposition.Apply, target, reason), null);
            return this;
        }

        internal StateRules PermitIf(TTrigger trigger, TState target, string name, Func<TFacts, bool> guard, TReason reason) =>
            AddIf(trigger, TransitionDisposition.Apply, target, name, guard, reason);

        internal StateRules RejectIf(TTrigger trigger, string name, Func<TFacts, bool> guard, TReason reason) =>
            AddIf(trigger, TransitionDisposition.Reject, null, name, guard, reason);

        internal StateRules RevalidateIf(TTrigger trigger, string name, Func<TFacts, bool> guard, TReason reason) =>
            AddIf(trigger, TransitionDisposition.Revalidate, null, name, guard, reason);

        internal StateRules AlreadySatisfiedIf(TTrigger trigger, string name, Func<TFacts, bool> guard, TReason reason) =>
            AddIf(trigger, TransitionDisposition.AlreadySatisfied, null, name, guard, reason);

        private StateRules AddIf(TTrigger trigger, TransitionDisposition disposition, TState? target, string name,
            Func<TFacts, bool> guard, TReason reason)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(guard);
            builder.Add(new(from, trigger, name, disposition, target, reason), guard);
            return this;
        }
    }
}
