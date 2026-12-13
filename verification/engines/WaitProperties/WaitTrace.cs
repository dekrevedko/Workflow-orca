using FsCheck;
using FsCheck.Fluent;

namespace OrcaCore.Verification.WaitProperties;

internal sealed record WaitTrace(Command[] Commands)
{
    private const int EventCount = 3;
    private static readonly Gen<Command> CommandGenerator = Gen.Elements(
        [Command.Register(0), Command.Register(1), .. Enumerable.Range(0, EventCount).Select(Command.Deliver)]);

    internal static Arbitrary<WaitTrace> Arbitrary { get; } = Arb.From(
        from first in Gen.Choose(0, 1)
        from eventId in Gen.Choose(0, EventCount - 1)
        from tail in Gen.Sized(size => CommandGenerator.ArrayOf(Math.Clamp(size, 1, 64)))
        select new WaitTrace([
            Command.Register(first), Command.Register(first), Command.Register(1 - first),
            Command.Deliver(eventId), Command.Register(first), Command.Deliver(eventId),
            Command.Deliver((eventId + 1) % EventCount), Command.Register(1 - first),
            Command.Deliver(eventId), .. tail
        ]),
        Shrink);

    private static IEnumerable<WaitTrace> Shrink(WaitTrace trace)
    {
        for (var length = trace.Commands.Length; length > 0; length /= 2)
        {
            for (var start = 0; start + length <= trace.Commands.Length; start++)
                yield return new WaitTrace([.. trace.Commands[..start], .. trace.Commands[(start + length)..]]);
        }
    }

    public override string ToString() => string.Join(" -> ", Commands.AsEnumerable());
}

internal readonly record struct Command(bool IsRegistration, int Number)
{
    internal static Command Register(int instance) => new(true, instance);
    internal static Command Deliver(int eventId) => new(false, eventId);
    public override string ToString() => IsRegistration ? $"register({Number})" : $"deliver({Number})";
}
