using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;

internal static class HostTrace
{
    // Business projection only. Use one run ID, relative UTC ticks, and a fresh
    // abstract turn per observed commit. Keep the observations separate from the commands.
    private sealed record Observation(long Version, long Ticks, int Kind, int Ordinal, int Outcome,
        int Run, int[] Nodes, int[] Changed, int Operation);
    private sealed record Trace(int Capacity, int[][] Graph, Observation[] Records);
    private delegate Task<string> Batch(IEnumerable<object> inputs);

    internal static async Task<int> RunAsync(string[] args, Func<string, IEnumerable<object>, bool, Task<string>> lean)
    {
        Task<string> Predict(IEnumerable<object> inputs) => lean(args[0], inputs, true);
        if (args[1] == "--replay-trace")
        {
            var trace = JsonSerializer.Deserialize<Trace>(File.ReadAllText(args[2])) ?? throw new InvalidDataException();
            await Verify(trace, Predict);
            Console.WriteLine($"Verified {trace.Records.Length} recorded transitions.");
            return 0;
        }

        Directory.CreateDirectory(args[2]);
        foreach (var mode in new[] { "parallel", "mapping", "cancel" })
        {
            var trace = await Capture(mode);
            var file = Path.Combine(args[2], mode + ".json");
            File.WriteAllText(file, JsonSerializer.Serialize(trace));
            try { await Verify(trace, Predict); }
            catch (Mismatch e)
            {
                var prefix = trace with { Records = trace.Records[..(e.Index + 1)] };
                File.WriteAllText(file + ".prefix.json", JsonSerializer.Serialize(prefix));
                Console.Error.WriteLine($"Replay with --replay-trace \"{file}.prefix.json\"");
                throw;
            }
            Console.WriteLine($"{mode}: {trace.Records.Length} real records and checkpoint matched.");
            if (mode != "parallel") continue;
            var join = Array.FindIndex(trace.Records, r => r.Kind == 3);
            var row = trace.Records[join];
            var nodes = row.Nodes.ToArray();
            nodes[row.Ordinal] = (int)DagNodeStateV1.Failed;
            foreach (var corrupted in new[] { row with { Nodes = nodes }, row with { Version = row.Version + 1 },
                row with { Changed = [] } })
            {
                var rows = trace.Records.ToArray();
                rows[join] = corrupted;
                try { await Verify(trace with { Records = rows }, Predict); }
                catch (Mismatch e) when (e.Index == join) { continue; }
                throw new InvalidDataException("Missed corrupted join at its first divergent record.");
            }
            try { await Verify(trace with { Capacity = 1 }, Predict); }
            catch (Mismatch e) when (e.Index == 2)
            {
                Console.WriteLine("Controls detected outcome, version, delta and admission capacity faults.");
                continue;
            }
            throw new InvalidDataException("Lean allowed two outstanding starts at capacity one.");
        }
        return 0;
    }

    private sealed class Mismatch(int index, string reason)
        : Exception($"First mismatch at record {index + 1}: {reason}")
    {
        public int Index => index;
    }

    private static async Task Verify(Trace trace, Batch predict)
    {
        if (trace.Records.Length == 0) throw new InvalidDataException("Empty production history.");
        var graph = trace.Graph.SelectMany(r => new long[] { r.Length }.Concat(r.Select(i => (long)i))).ToArray();
        var reducer = new List<long> { 4, trace.Graph.Length };
        var composed = new List<long> { 12, trace.Capacity, trace.Graph.Length };
        reducer.AddRange(graph);
        composed.AddRange(graph);
        var requests = new List<object>();
        foreach (var r in trace.Records)
        {
            var arg = r.Kind == 3 ? 3 * r.Ordinal + r.Outcome : r.Ordinal;
            reducer.AddRange([1, r.Version, r.Ticks, r.Kind, arg]);
            requests.Add(reducer.ToArray());
            if (r.Kind is not (0 or 5))
                composed.AddRange([r.Ticks, r.Kind switch { 1 => 1, 2 => 2, 3 => 3 + r.Outcome, 4 => 6, _ => -1 }, r.Ordinal]);
            requests.Add(composed.ToArray());
        }
        using var reader = new StringReader(await predict(requests));
        long[] Next() => JsonSerializer.Deserialize<long[]>(reader.ReadLine() ??
            throw new InvalidDataException("Missing Lean prefix.")) ?? throw new InvalidDataException();
        int[] previous = [];
        long[]? closure = null;
        var operation = 0;
        for (var i = 0; i < trace.Records.Length; i++)
        {
            var r = trace.Records[i];
            long[] actual = [r.Version, r.Ticks, r.Run, ..r.Nodes.Select(n => (long)n)];
            var reduced = Next();
            var predicted = Next();
            if (!reduced.SequenceEqual(new long[] { 1 }.Concat(actual)))
                throw new Mismatch(i, $"reducer {JsonSerializer.Serialize(reduced)}, observed {JsonSerializer.Serialize(actual)}");
            if (r.Kind != 5) operation++;
            if (r.Operation != operation || (r.Kind == 5) != (closure != null))
                throw new Mismatch(i, "incorrect atomic terminal grouping");
            var changes = i == 0 ? [] : Enumerable.Range(0, previous.Length).Where(j => previous[j] != r.Nodes[j]).ToArray();
            if (!changes.SequenceEqual(r.Changed)) throw new Mismatch(i, "node delta");
            previous = r.Nodes;
            if (closure != null && !actual.SequenceEqual(closure)) throw new Mismatch(i, "terminal companion");
            closure = null;
            if (predicted.Length == actual.Length && predicted[0] == r.Version + 1 && r.Kind != 5)
            {
                // Execution closes atomically. The reducer above also checked the pre-closure record.
                if (!predicted.Skip(3).SequenceEqual(actual.Skip(3))) throw new Mismatch(i, "pre-closure nodes");
                closure = predicted;
            }
            else if (!predicted.SequenceEqual(actual))
                throw new Mismatch(i, $"composed {JsonSerializer.Serialize(predicted)}, observed {JsonSerializer.Serialize(actual)}");
        }
        if (closure != null) throw new Mismatch(trace.Records.Length - 1, "missing terminal companion");
        if (reader.ReadLine() != null) throw new InvalidDataException("Extra Lean output.");
    }

    private sealed class Gate : IStep<int>
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            if (context.State == 0)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            return new StepResult.Completed();
        }
    }

    private static async Task<Trace> Capture(string mode)
    {
        const int capacity = 2;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        var gate = new Gate();
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(input => input).Then<Gate>().End(state => state.Value).Build();
        var dag = Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var first = dag.Node(DagNodeId.Create("first"), child.Reference).MapInput(_ =>
            mode == "mapping" ? throw new InvalidOperationException("Controlled mapper failure") : 0);
        if (mode == "parallel")
            dag.Node(DagNodeId.Create("second"), child.Reference).MapInput(_ => 1);
        dag.Node(DagNodeId.Create("last"), child.Reference).DependsOn(first).MapInput(x => x.OutputOf(first) + 2);

        using var host = Host.CreateDefaultBuilder().ConfigureLogging(b => b.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddOrcaCoreInMemoryDurableProvider();
                services.AddSingleton(gate);
                services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
                {
                    StructuredExecution = new StructuredExecutionHostOptions
                    { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                    ResourcePools = new DurableResourcePoolOptions
                    { PartitionId = ResourceGovernancePartitionId.Create("lean-trace"), Pools = [] }
                }).AddWorkflow(child);
                services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = capacity });
            }).Build();
        var store = host.Services.GetRequiredService<IWorkflowEventStore>();
        var definition = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(dag.Build()).GetHandleOrThrow();
        await host.StartAsync(token);
        try
        {
            var run = (await definition.StartOrGetAsync(7, StartIdempotencyKey.Create("lean-" + mode), token)).GetHandleOrThrow();
            var stream = WorkflowStreamId.ForDagRun(run.RunId.Value);
            if (mode != "mapping") await gate.Entered.Task.WaitAsync(token);
            if (mode == "parallel")
            {
                // Keep root zero in flight until root one has durably joined.
                while (!(await store.LoadDagRunTailAsync(stream, StreamVersion.Empty, token))
                    .Any(r => r.Kind == DagRunRecordKindV1.ChildJoined && r.ChangedNodes.Any(n => n.Ordinal == 1)))
                    await Task.Delay(20, token);
            }
            if (mode == "cancel" && await run.RequestCancellationAsync(token) != DagCancellationRequestStatus.Requested)
                throw new InvalidDataException("Missing cancellation barrier.");
            gate.Release.TrySetResult();
            var status = (await run.WaitForTerminalAsync(token)).Status;
            var expected = mode switch
            {
                "parallel" => DagRunStatus.Succeeded, "mapping" => DagRunStatus.Failed, _ => DagRunStatus.Cancelled
            };
            if (status != expected) throw new InvalidDataException($"{mode}: unexpected {status}");
            var records = await store.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            var checkpoint = (await store.LoadDagRunCheckpointAsync(stream, token)).Value;
            var snapshot = DagRunStoreRules.ReadCheckpoint(checkpoint);
            var created = records.First().CreationSnapshot ?? throw new InvalidDataException("No creation.");
            var nodes = created.Nodes.Select(n => (int)n.State).ToArray();
            var operations = new Dictionary<Guid, int>();
            var rows = new List<Observation>();
            DagRunSnapshotV1? replay = null;
            foreach (var r in records)
            {
                if (r.RunId != run.RunId.Value || r.OperationId == Guid.Empty)
                    throw new InvalidDataException("Invalid identity.");
                operations.TryAdd(r.OperationId, operations.Count + 1);
                foreach (var change in r.ChangedNodes) nodes[change.Ordinal] = (int)change.State;
                var target = r.Kind switch
                {
                    DagRunRecordKindV1.InputAdmitted => r.ChangedNodes.Single(),
                    DagRunRecordKindV1.MappingFailed => r.ChangedNodes.Single(n => n.State == DagNodeStateV1.Failed),
                    DagRunRecordKindV1.ChildJoined => r.ChangedNodes.Single(n => n.State is
                        DagNodeStateV1.Succeeded or DagNodeStateV1.Cancelled or DagNodeStateV1.Failed),
                    _ => null
                };
                if (r.Kind == DagRunRecordKindV1.InputAdmitted &&
                    (target!.InputWrite is not { } input || JsonSerializer.Deserialize<int>(input.Bytes) != target.Ordinal))
                    throw new InvalidDataException($"Unexpected authored input at {r.StreamVersion.Value}.");
                if (r.Kind == DagRunRecordKindV1.ChildJoined && target!.State == DagNodeStateV1.Succeeded)
                {
                    if (target.OutputWrite is not { } value || JsonSerializer.Deserialize<int>(value.Bytes) != target.Ordinal)
                        throw new InvalidDataException($"Unexpected child output at {r.StreamVersion.Value}.");
                    JoinCases.VerifyRecoveredOutput(snapshot.Nodes[target.Ordinal], value);
                }
                var outcome = r.Kind != DagRunRecordKindV1.ChildJoined ? 0 : target!.State switch
                {
                    DagNodeStateV1.Succeeded => 0, DagNodeStateV1.Failed => 1, _ => 2
                };
                rows.Add(new(r.StreamVersion.Value, (r.UpdatedAt - created.CreatedAt).Ticks, (int)r.Kind,
                    target?.Ordinal ?? 0, outcome, (int)r.State, [..nodes],
                    r.ChangedNodes.Select(n => n.Ordinal).Order().ToArray(), operations[r.OperationId]));
                replay = DagRunStateReducer.Apply(replay, r);
            }
            if (replay == null || !DagRunStoreRules.CheckpointBytes(replay).SequenceEqual(checkpoint.Payload))
                throw new InvalidDataException("Stored checkpoint differs from replay.");
            if (mode == "mapping" && !rows.Any(r => r.Kind == 2)) throw new InvalidDataException("Missing mapping failure.");
            return new(capacity, created.Graph.Nodes.Select(n => n.DirectDependencies.ToArray()).ToArray(), rows.ToArray());
        }
        finally
        {
            gate.Release.TrySetResult();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await host.StopAsync(stop.Token);
        }
    }
}
