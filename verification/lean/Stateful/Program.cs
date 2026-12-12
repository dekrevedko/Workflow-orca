using FsCheck;
using FsCheck.Fluent;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Orca.Verification.Stateful;

const ulong defaultSeed = 20261211;
const ulong defaultGamma = 1442695040888963407;

var negative = args.Contains("--negative-control", StringComparer.Ordinal);
var seedArguments = args.Where(a => a != "--negative-control").ToArray();
var seed = defaultSeed;
var gamma = defaultGamma;
if (seedArguments.Length != 0 &&
    (seedArguments.Length != 3 || seedArguments[0] != "--seed" ||
        !ulong.TryParse(seedArguments[1], out seed) || !ulong.TryParse(seedArguments[2], out gamma) ||
        gamma % 2 == 0))
{
    Console.Error.WriteLine("Usage: Stateful [--seed SEED ODD_GAMMA] [--negative-control]");
    return 2;
}

var coverage = new Dictionary<string, int>(StringComparer.Ordinal);
var runner = new HistoryRunner();
Console.WriteLine($"Replay with --seed {seed} {gamma}{(negative ? " --negative-control" : "")}");

var command =
    from kind in Gen.Elements(Enum.GetValues<ActionKind>())
    from actor in Gen.Choose(0, 2)
    from argument in Gen.Elements(0, 1, 2, 3, 4, 5, 8, 15, 31)
    select new Command(kind, actor, argument);

var historyGenerator = Gen.Sized(size => Gen.Choose(8, 16 + size)
        .SelectMany(length => command.ArrayOf(length)))
    .Select(commands => new History(commands));
var histories = Arb.From(historyGenerator, Shrink);

var config = Config.Quick.WithMaxTest(500).WithStartSize(1).WithEndSize(80)
    .WithReplay(FSharpOption<Replay>.Some(new Replay(new Rnd(seed, gamma), FSharpOption<int>.None)))
    .WithRunner(runner);
var property = Prop.ForAll(histories, (History history) =>
    HistoryCheck.Run(history, negative, coverage).GetAwaiter().GetResult());
Check.One(config, property);

if (negative)
{
    if (runner.Result is TestResult.Failed && runner.LastShrink is { Commands.Length: 4 } minimal &&
        runner.Original is { } original && original.Commands.Length > minimal.Commands.Length)
    {
        try
        {
            HistoryCheck.Run(minimal, true, []).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("receipt result version:", StringComparison.Ordinal) &&
            ex.Message.EndsWith("DAG_STALE_FENCE (negative control)", StringComparison.Ordinal))
        {
            HistoryCheck.Run(minimal, false, []).GetAwaiter().GetResult();
            Console.WriteLine($"Negative control shrank {original.Commands.Length} commands to {minimal.Commands.Length}.");
            Console.WriteLine($"Minimized counterexample: {minimal}");
            return 0;
        }
    }
    Console.Error.WriteLine("Expected the injected defect to shrink to a four-command counterexample.");
    return 1;
}

if (runner.Result is not TestResult.Passed)
    return 1;

foreach (var (label, count) in coverage.OrderBy(entry => entry.Key, StringComparer.Ordinal))
    Console.WriteLine($"{label}: {count}");
foreach (var required in new[]
{
    "granted turn", "queued behind active turn", "FIFO head respected", "owner busy", "renewed turn",
    "expired turn", "released turn", "old release during new turn", "cancelled waiter", "committed admission",
    "replayed after fence loss", "DAG_STALE_FENCE", "DAG_VERSION_CONFLICT", "DAG_TURN_ALREADY_COMMITTED"
})
{
    if (coverage.ContainsKey(required))
        continue;
    Console.Error.WriteLine($"Required coverage missing: {required}");
    return 1;
}
return 0;

static IEnumerable<History> Shrink(History history)
{
    // Try dropping large contiguous blocks first, then individual commands.
    var commands = history.Commands;
    for (var width = commands.Length; width > 0; width /= 2)
    {
        for (var start = 0; start + width <= commands.Length; start++)
            yield return new([..commands.Take(start), ..commands.Skip(start + width)]);
    }

    for (var index = 0; index < commands.Length; index++)
    {
        if (commands[index].Actor != 0)
        {
            var candidate = commands.ToArray();
            candidate[index] = commands[index] with { Actor = 0 };
            yield return new(candidate);
        }

        for (var argument = 0; argument < commands[index].Argument; argument++)
        {
            var candidate = commands.ToArray();
            candidate[index] = commands[index] with { Argument = argument };
            yield return new(candidate);
        }
    }
}

internal sealed class HistoryRunner : IRunner
{
    internal TestResult? Result { get; private set; }
    internal History? Original { get; private set; }
    internal History? LastShrink { get; private set; }

    public void OnStartFixture(Type type) { }

    public void OnArguments(int number, FSharpList<object> arguments,
        FSharpFunc<int, FSharpFunc<FSharpList<object>, string>> every)
    {
        Original = (History)arguments.Head;
        LastShrink = null;
    }

    public void OnShrink(FSharpList<object> arguments, FSharpFunc<FSharpList<object>, string> everyShrink) =>
        LastShrink = (History)arguments.Head;

    public void OnFinished(string name, TestResult result)
    {
        Result = result;
        var output = FsCheck.Runner.onFinishedToString(name, result);
        if (result is TestResult.Passed)
            Console.WriteLine(output);
        else
            Console.Error.WriteLine(output);
    }
}
