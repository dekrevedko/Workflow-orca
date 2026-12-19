using FsCheck.Fluent;
using Microsoft.Coyote;
using Microsoft.Coyote.Rewriting;
using Microsoft.Coyote.SystematicTesting;
using Microsoft.Coyote.Runtime;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Providers.InMemory;
using OrcaCore.Verification;

if (args is ["--schedule"])
{
    if (!RewritingEngine.IsAssemblyRewritten(typeof(Program).Assembly))
        throw new InvalidOperationException("Missing probe rewrite");
    return BindingRace.Explore();
}

if (args is ["--schedule-runtime"])
{
    if (!RewritingEngine.IsAssemblyRewritten(typeof(Program).Assembly))
        throw new InvalidOperationException("Missing probe rewrite");
    int overlap = 0;
    using var engine = TestingEngine.Create(Configuration.Create().WithTestingIterations(100)
        .WithRandomGeneratorSeed(31).WithPartiallyControlledConcurrencyAllowed(false), async () =>
    {
        var result = await RunAsync(new Scenario(2, false, false), true, () => overlap++);
        if (result != null) throw new InvalidDataException(result);
        await Observation.HubAsync();
    });
    engine.Run();
    Console.WriteLine(engine.GetReport());
    if (!string.IsNullOrEmpty(engine.ReproducibleTrace)) File.WriteAllText("start.trace", engine.ReproducibleTrace);
    engine.ThrowIfBugFound();
    foreach (var call in engine.TestReport.UncontrolledInvocations) Console.WriteLine($"Uncontrolled {call}");
    if (engine.TestReport.InternalErrors.Count != 0 || engine.TestReport.UncontrolledInvocations.Count != 0 ||
        engine.TestReport.NumOfExploredFairPaths != 100 || overlap == 0)
        throw new InvalidOperationException($"Incomplete start exploration, overlaps {overlap}");
    Console.WriteLine($"Two drivers entered wait selection in {overlap} schedules");
    return 0;
}
var histories = Arb.From(
    from starts in Gen.Choose(2, 9)
    from cancel in Gen.Elements(true, false)
    from foreign in Gen.Elements(true, false)
    select new Scenario(starts, cancel, foreign),
    x => x.Starts > 2 ? [x with { Starts = 2 }] : Array.Empty<Scenario>());
return TraceRunner.Run(args, "durable starts", histories, async (x, control) =>
{
    await Observation.RunAsync(x.Starts).WaitAsync(TimeSpan.FromSeconds(10));
    return await RunAsync(x, false, () => { }, control);
}, "Control counts a duplicate registration", 100);

static async Task<string?> RunAsync(Scenario scenario, bool scheduled, Action overlap, bool control = false)
{
    using var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
    var store = services.GetRequiredService<IWorkflowEventStore>();
    var projections = services.GetRequiredService<IWorkflowProjectionStore>();
    var contract = WorkflowEventContract.Create(EventName.Create("approve"), EventContractVersion.Initial);
    var correlation = CorrelationId.Create("same");
    int calls = 0;
    using var interrupted = new CancellationTokenSource();
    var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
        .Init<int>(n => n).Wait(contract, _ =>
        {
            if (Interlocked.Increment(ref calls) == 2) overlap();
            if (scenario.Cancel && calls == 1) interrupted.Cancel();
            if (scheduled) SchedulingPoint.Interleave();
            return correlation;
        }).End(WorkflowOutcomeName.Create("done")).Build();

    async Task<InstanceId> Start(string key, CancellationToken token)
    {
        var runtime = new DurableWorkflowRuntime(new DurableCommandProcessor(store),
            new DurableDefinitionRegistry(services), TimeProvider.System, projectionStore: projections);
        runtime.RegisterDefinition(definition);
        return (await runtime.StartOrGetAsync<int, int>(key, definition.DefinitionId, DefinitionVersion.Initial, 42, token)).InstanceId;
    }

    if (scenario.Cancel)
    {
        try { await Start("key", new CancellationToken(true)); return "cancelled start completed"; }
        catch (OperationCanceledException) { }
        try { await Start("key", interrupted.Token); }
        catch (OperationCanceledException) when (interrupted.IsCancellationRequested) { }
        if (!interrupted.IsCancellationRequested) return "missed cancellation boundary";
    }
    var left = Task.Run(() => Start("key", default));
    var right = Task.Run(() => Start("key", default));
    var owner = await left;
    if (!owner.Equals(await right)) return "different start identities";
    for (int i = 2; i < scenario.Starts; i++)
        if (!owner.Equals(await Start("key", default))) return "replay changed identity";
    if (scenario.Foreign)
    {
        try { await Start("other", default); return "accepted conflicting wait"; }
        catch (AmbiguousWaitRegistrationException) { }
    }
    var matches = await projections.FindActiveWaitsAsync(definition.DefinitionId, contract.EventName,
        contract.Version, correlation, default);
    var events = await store.LoadTailAsync(new WorkflowStreamId(owner), StreamVersion.Empty, default);
    if (matches.Count != 1 || !matches[0].InstanceId.Equals(owner) || matches[0].ActiveWaits.Count != 1 ||
        events.OfType<WorkflowStartedEvent>().Count() != 1) return "lost single owner";
    return events.OfType<WorkflowWaitRegisteredEvent>().Count() + (control ? 1 : 0) == 1
        ? null : "duplicate wait registration";
}

internal sealed record Scenario(int Starts, bool Cancel, bool Foreign);
