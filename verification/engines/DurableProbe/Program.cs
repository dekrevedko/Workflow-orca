using Microsoft.Coyote;
using Microsoft.Coyote.Rewriting;
using Microsoft.Coyote.SystematicTesting;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using OrcaCore.Verification;

if (!RewritingEngine.IsAssemblyRewritten(typeof(Program).Assembly))
    throw new InvalidOperationException("Missing probe rewrite");

foreach (bool release in new[] { false, true })
{
    const int paths = 50;
    var config = Configuration.Create().WithTestingIterations(paths).WithRandomGeneratorSeed(17)
        .WithPartiallyControlledConcurrencyAllowed(false);
    int first = 0, second = 0;
    async Task Explore()
    {
        using var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = services.GetRequiredService<IWorkflowEventStore>();
        if (!RewritingEngine.IsAssemblyRewritten(store.GetType().Assembly))
            throw new InvalidOperationException("Missing provider rewrite");
        if (await ContinuationRace.RunAsync(store, services.GetRequiredService<IWorkflowOutboxStore>(),
            services.GetRequiredService<ITimerScheduler>(), 5, release,
            Guid.Parse("0190f57c-6e62-7a10-8234-220ad176aaaf"), CancellationToken.None)) first++;
        else second++;
    }

    using var engine = TestingEngine.Create(config, Explore);
    engine.Run();
    Console.WriteLine(engine.GetReport());
    if (!string.IsNullOrEmpty(engine.ReproducibleTrace))
        File.WriteAllText("durable.trace", engine.ReproducibleTrace);
    engine.ThrowIfBugFound();
    foreach (var call in engine.TestReport.UncontrolledInvocations) Console.WriteLine($"Uncontrolled: {call}");
    if (engine.TestReport.InternalErrors.Count != 0 || engine.TestReport.UncontrolledInvocations.Count != 0 ||
        engine.TestReport.NumOfExploredFairPaths != paths || first + second != paths || first == 0 || second == 0)
        throw new InvalidOperationException("Incomplete durable exploration or missing writer order");
    Console.WriteLine($"Stale {(release ? "release" : "retry")}: first writer {first}, replacement writer {second}.");
}
