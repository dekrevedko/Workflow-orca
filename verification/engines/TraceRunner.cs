using FsCheck;
using FsCheck.Fluent;
using Microsoft.FSharp.Core;

namespace OrcaCore.Verification;

internal static class TraceRunner
{
    internal static int Run<T>(string[] args, string name, Arbitrary<T> traces, Func<T, bool, Task<string?>> check, string control, int cases = 500)
    {
        var negativeControl = args.Length > 0 && args[0] == "--negative-control";
        var replayArgs = negativeControl ? args[1..] : args;
        var seed = 12345UL;
        var gamma = 67891UL;
        FSharpOption<int>? size = null;
        if (replayArgs.Length != 0)
        {
            if (replayArgs.Length is < 3 or > 4 || replayArgs[0] != "--replay" ||
                !ulong.TryParse(replayArgs[1], out seed) || !ulong.TryParse(replayArgs[2], out gamma) ||
                (gamma & 1) == 0)
            {
                return Usage();
            }

            if (replayArgs.Length == 4)
            {
                if (!int.TryParse(replayArgs[3], out var replaySize) || replaySize < 0)
                    return Usage();

                size = FSharpOption<int>.Some(replaySize);
            }
        }

        var config = Config.QuickThrowOnFailure
            .WithMaxTest(cases)
            .WithStartSize(12)
            .WithEndSize(64)
            .WithReplay(FSharpOption<Replay>.Some(new Replay(new Rnd(seed, gamma), size)));
        Console.WriteLine($"FsCheck {name} seed {seed}, gamma {gamma}, size {size?.Value.ToString() ?? "generated"}.");
        if (negativeControl)
            Console.WriteLine(control);

        try
        {
            Check.One(config, Prop.ForAll(traces, trace =>
            {
                var mismatch = check(trace, negativeControl).GetAwaiter().GetResult();
                return (mismatch is null).Label(mismatch ?? name);
            }));
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("Usage: <pilot> [--negative-control] [--replay SEED ODD_GAMMA [SIZE]]");
        return 2;
    }
}
