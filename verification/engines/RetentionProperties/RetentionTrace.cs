using FsCheck;
using FsCheck.Fluent;

namespace OrcaCore.Verification.RetentionProperties;

internal enum Protection { None, Pin, PhysicalWork }

internal sealed record RetentionTrace(int Capacity, int MaxAge, Admission[] Additional)
{
    private static readonly Gen<Admission> AdmissionGenerator =
        from advance in Gen.Choose(0, 4)
        from protection in Gen.Elements(Enum.GetValues<Protection>())
        select new Admission(advance, protection);

    internal static Arbitrary<RetentionTrace> Arbitrary { get; } = Arb.From(
        from capacity in Gen.Choose(1, 5)
        from age in Gen.Choose(1, 15)
        from size in Gen.Choose(1, 15)
        from additional in AdmissionGenerator.ArrayOf(size)
        select new RetentionTrace(capacity, age, additional),
        Shrink);

    private static IEnumerable<RetentionTrace> Shrink(RetentionTrace trace)
    {
        if (trace.Additional.Length > 0)
            yield return trace with { Additional = [] };
        if (trace.Capacity != 1)
            yield return trace with { Capacity = 1 };
        if (trace.MaxAge != 1)
            yield return trace with { MaxAge = 1 };
    }

    public override string ToString() =>
        $"Capacity {Capacity}, age {MaxAge}, additional [{string.Join(", ", Additional.AsEnumerable())}]";
}

internal sealed record Admission(int Advance, Protection Protection);
