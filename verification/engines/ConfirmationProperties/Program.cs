using FsCheck.Fluent;
using Microsoft.Coyote;
using Microsoft.Coyote.Rewriting;
using Microsoft.Coyote.SystematicTesting;
using OrcaCore.Verification;
using History = Reconciliation.History;

if (args is ["--schedule"])
{
    if (!RewritingEngine.IsAssemblyRewritten(typeof(Program).Assembly))
        throw new InvalidOperationException("Missing probe rewrite");
    int left = 0, right = 0;
    using var engine = TestingEngine.Create(Configuration.Create().WithTestingIterations(100)
        .WithRandomGeneratorSeed(47).WithPartiallyControlledConcurrencyAllowed(false), async () =>
    {
        var error = await Reconciliation.CompareAsync(new History(2, 2, 2, true), false,
            won => { if (won) left++; else right++; });
        if (error != null) throw new InvalidDataException(error);
    });
    engine.Run();
    Console.WriteLine(engine.GetReport());
    if (!string.IsNullOrEmpty(engine.ReproducibleTrace)) File.WriteAllText("confirmation.trace", engine.ReproducibleTrace);
    engine.ThrowIfBugFound();
    foreach (var call in engine.TestReport.UncontrolledInvocations) Console.WriteLine($"Uncontrolled {call}");
    if (engine.TestReport.InternalErrors.Count != 0 || engine.TestReport.UncontrolledInvocations.Count != 0 ||
        engine.TestReport.NumOfExploredFairPaths != 100 || left + right != 100 || left == 0 || right == 0)
        throw new InvalidOperationException("Incomplete confirmation exploration");
    Console.WriteLine($"Confirmation winners {left} / {right}");
    return 0;
}
var cases = Arb.From(
    from units in Gen.Choose(1, 12)
    from pools in Gen.Choose(1, 5)
    from retries in Gen.Choose(1, 8)
    from reverse in Gen.Elements(true, false)
    select new History(units, pools, retries, reverse),
    h => h.Units > 0 ? [h with { Units = 0, Pools = 1, Retries = 1 }] : Array.Empty<History>());
return TraceRunner.Run(args, "resource reconciliation", cases,
    (h, control) => Reconciliation.CompareAsync(h, control), "Control accepts a mismatched generation");
