using Microsoft.Coyote;
using Microsoft.Coyote.Rewriting;
using Microsoft.Coyote.Runtime;
using Microsoft.Coyote.SystematicTesting;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;

// Both hosts observed the same absent key. Race their actual conditional
// appends independently of the runtime's unsupported ExecutionContext capture.
internal static class BindingRace
{
    private const string Key = "competing-starts";
    private const string WrongCount = "Expected exactly one successful start append.";

    internal static int Explore()
    {
        static Configuration Strict(uint paths) => Configuration.Create().WithTestingIterations(paths)
            .WithRandomGeneratorSeed(31).WithPartiallyControlledConcurrencyAllowed(false);

        using var negative = TestingEngine.Create(Strict(1), async () => { _ = await RaceAsync(omitBinding: true); });
        negative.Run();
        if (negative.TestReport.InternalErrors.Count != 0 || negative.TestReport.UncontrolledInvocations.Count != 0 ||
            !negative.TestReport.BugReports.Any(message => message.Contains(WrongCount, StringComparison.Ordinal)))
            throw new InvalidOperationException("The missing-binding control did not expose two starts. " + negative.GetReport());
        Console.WriteLine("Missing binding admitted two starts as expected in the control.");

        int left = 0, right = 0, hubs = 0;
        using var engine = TestingEngine.Create(Strict(100), async () =>
        {
            if (await RaceAsync(omitBinding: false)) left++;
            else right++;
            await Observation.HubAsync();
            hubs++;
        });
        engine.Run();
        Console.WriteLine(engine.GetReport());
        if (!string.IsNullOrEmpty(engine.ReproducibleTrace)) File.WriteAllText("start-binding.trace", engine.ReproducibleTrace);
        engine.ThrowIfBugFound();
        if (engine.TestReport.InternalErrors.Count != 0 || engine.TestReport.UncontrolledInvocations.Count != 0 ||
            engine.TestReport.NumOfExploredFairPaths != 100 || left + right != 100 || left == 0 || right == 0 || hubs != 100)
            throw new InvalidOperationException($"Incomplete binding exploration. Left {left}, right {right}, hub {hubs}.");
        Console.WriteLine($"Start binding winners. Left {left}, right {right}, hub races {hubs}.");
        return 0;
    }

    private static async Task<bool> RaceAsync(bool omitBinding)
    {
        using var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = services.GetRequiredService<IWorkflowEventStore>();
        if (!RewritingEngine.IsAssemblyRewritten(store.GetType().Assembly))
            throw new InvalidOperationException("Missing InMemory rewrite");
        var bindings = services.GetRequiredService<IWorkflowStartIdempotencyStore>();
        var definition = DefinitionId.Parse("77410012-4cef-4f98-b993-a7587b761001");
        var version = DefinitionVersion.Initial;
        const string schema = "definition-v1", input = "same-input";
        ProviderCommitBatch Candidate(string identity)
        {
            var id = InstanceId.Parse(identity);
            return new ProviderCommitBatch
            {
                StreamId = new WorkflowStreamId(id), ExpectedVersion = StreamVersion.Empty,
                Events = [new WorkflowStartedEvent
                {
                    EventId = EventId.Create(identity), InstanceId = id, OccurredAt = DateTimeOffset.UnixEpoch,
                    CommandId = new CommandId(id.Value), CausationId = new CausationId(id.Value),
                    DefinitionId = definition, DefinitionVersion = version, IdempotencyKey = Key,
                    DefinitionFingerprint = schema, InputFingerprint = input
                }],
                StartIdempotencyOperations = omitBinding ? [] : [new StartIdempotencyWrite(Key, id, definition, version, schema, input)]
            };
        }

        var left = Candidate("77410012-4cef-4f98-b993-a7587b761002");
        var right = Candidate("77410012-4cef-4f98-b993-a7587b761003");
        var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int readers = 0;
        async Task ReadUnboundKeyAsync()
        {
            if ((await bindings.GetStartedAsync(Key, default)).HasValue) throw new InvalidDataException("Already bound");
            if (Interlocked.Increment(ref readers) == 2) bothRead.SetResult();
            await bothRead.Task;
            SchedulingPoint.Interleave();
        }
        var a = Task.Run(async () => { await ReadUnboundKeyAsync(); return await store.AppendAsync(left, default); });
        var b = Task.Run(async () => { await ReadUnboundKeyAsync(); return await store.AppendAsync(right, default); });
        var first = await a;
        var second = await b;
        if (first.IsFailure && second.IsFailure) throw new InvalidDataException("Both start candidates were rejected.");
        if (first.IsSuccess && second.IsSuccess) throw new InvalidDataException(WrongCount);
        var won = first.IsSuccess ? left : right;
        var lost = first.IsSuccess ? right : left;
        var rejection = (first.IsSuccess ? second : first).Error;
        if ((first.IsSuccess ? first : second).Value.NewVersion.Value != 1 ||
            rejection is not WorkflowConcurrencyException ||
            rejection.Message != EventStoreConflict.StartIdempotencyKeyAlreadyExists(Key).Error.Message)
            throw new InvalidDataException("Wrong start conflict or stream version.");
        var stored = await bindings.GetStartedAsync(Key, default);
        var expected = new StartedWorkflowIdempotencyRecord(Key, won.StreamId.InstanceId, definition, version, schema, input);
        if (!stored.HasValue || stored.Value != expected ||
            !(await store.LoadTailAsync(won.StreamId, StreamVersion.Empty, default)).SequenceEqual(won.Events) ||
            (await store.LoadTailAsync(lost.StreamId, StreamVersion.Empty, default)).Count != 0)
            throw new InvalidDataException("The binding and the only committed start must agree.");
        return first.IsSuccess;
    }
}
