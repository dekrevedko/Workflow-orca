using Microsoft.Coyote;
using Microsoft.Coyote.Rewriting;
using Microsoft.Coyote.SystematicTesting;
using OrcaCore.Engine.Durable.Driver;

internal static class Election
{
    private sealed class Clock : TimeProvider
    {
        internal int Due;
        public override DateTimeOffset GetUtcNow() =>
            DateTimeOffset.UnixEpoch.AddTicks(Volatile.Read(ref Due));
    }

    internal static int Explore()
    {
        if (!RewritingEngine.IsAssemblyRewritten(typeof(Election).Assembly) ||
            !RewritingEngine.IsAssemblyRewritten(typeof(DurablePolicyWinnerSelector).Assembly))
            throw new InvalidOperationException("Missing policy rewrite");

        foreach (bool cancel in new[] { false, true })
        {
            int result = 0, timeout = 0;
            using var engine = TestingEngine.Create(Configuration.Create().WithTestingIterations(100)
                .WithRandomGeneratorSeed(71).WithPartiallyControlledConcurrencyAllowed(false), async () =>
            {
                var clock = new Clock();
                int callbacks = 0;
                var selector = new DurablePolicyWinnerSelector(clock, DateTimeOffset.UnixEpoch.AddTicks(1),
                    () => Interlocked.Increment(ref callbacks), ex => ex is OperationCanceledException);
                if (selector.OnTimer() != TimeSpan.FromTicks(1)) throw new InvalidDataException("Lost rearm");
                if (cancel) clock.Due = 1;
                var author = Task.Run(async () =>
                {
                    if (cancel) selector.ObserveException(new OperationCanceledException());
                    else
                    {
                        try { await selector.ObserveAsync(() => ValueTask.FromResult(1), default); }
                        catch (OperationCanceledException) when (clock.Due == 1) { }
                    }
                });
                var timer = Task.Run(() =>
                {
                    Volatile.Write(ref clock.Due, 1);
                    selector.OnTimer();
                });
                await author;
                await timer;
                var won = await selector.WaitForResultAsync(author);
                selector.OnTimer();
                selector.ObserveException(new OperationCanceledException());
                if (won != await selector.WaitForResultAsync(author) || callbacks != (won ? 0 : 1))
                    throw new InvalidDataException("Policy winner or timeout count changed");
                if (won) result++; else timeout++;
            });
            engine.Run();
            Console.WriteLine(engine.GetReport());
            if (!string.IsNullOrEmpty(engine.ReproducibleTrace))
                File.WriteAllText($"election-{cancel}.trace", engine.ReproducibleTrace);
            engine.ThrowIfBugFound();
            foreach (var call in engine.TestReport.UncontrolledInvocations) Console.WriteLine($"Uncontrolled {call}");
            if (engine.TestReport.InternalErrors.Count != 0 || engine.TestReport.UncontrolledInvocations.Count != 0 ||
                engine.TestReport.NumOfExploredFairPaths != 100 || result + timeout != 100 || result == 0 || timeout == 0)
                throw new InvalidOperationException($"Incomplete election {result} / {timeout}");
            Console.WriteLine($"Cancellation={cancel}, selected caller {result}, deadline {timeout}");
        }
        return 0;
    }
}
