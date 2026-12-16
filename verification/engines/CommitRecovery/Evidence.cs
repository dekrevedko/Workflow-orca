using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Serialization;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;

namespace CommitRecovery;

internal sealed record Write(int Version, int Code, int Result)
{
    internal static Write From(ProviderCommitBatch batch, int result) =>
        new(checked((int)batch.ExpectedVersion.Value), batch.Events switch
        {
            [WorkflowExecutionPositionChangedEvent] => 0,
            [WorkflowStepCompletedEvent step] => Visit(step.StepPath),
            [WorkflowCompletedEvent { OutcomeName: "finished" }, WorkflowTerminalEvent { Status: WorkflowInstanceStatus.Completed }] => -1,
            _ => throw new InvalidDataException("Unexpected commit shape")
        }, result);

    internal static int Visit(string path) => path switch
    {
        "root/1" => 1, "root/2" => 2, "root/3" => 3,
        _ => throw new InvalidDataException($"Unknown step path {path}")
    };
}

internal sealed class Evidence(Process lean, CancellationToken token)
{
    private async Task<int[]> Query(IEnumerable<Write> writes)
    {
        int[] input = [18, 3, .. writes.SelectMany(w => new[] { w.Version, w.Code, w.Result })];
        return await PredictAsync(input);
    }

    internal async Task<int[]> PredictAsync(int[] input)
    {
        await lean.StandardInput.WriteLineAsync(JsonSerializer.Serialize(input));
        var line = await lean.StandardOutput.ReadLineAsync(token);
        return JsonSerializer.Deserialize<int[]>(line ?? throw new EndOfStreamException()) ?? throw new InvalidDataException();
    }

    internal async Task<string> CheckAsync(IWorkflowEventStore store, InstanceId id, List<Write> writes, bool terminal)
    {
        var stream = new WorkflowStreamId(id);
        var events = await store.LoadTailAsync(stream, StreamVersion.Empty, token);
        var checkpoint = await store.LoadCheckpointAsync(id, token);
        var saved = checkpoint.HasValue ? checkpoint.Value : null;
        var replay = DurableWorkflowAggregate.Rehydrate(id, null, events);
        var restored = await new DurableAggregateLoader(store).LoadAsync(id, token);
        var visits = events.OfType<WorkflowStepCompletedEvent>().Select(e => Write.Visit(e.StepPath)).ToArray();
        var admission = events.Last() is WorkflowExecutionPositionChangedEvent;
        // Position markers carry no path. Only the envelope records the admitted cursor.
        var cursor = admission ? $"root/{visits.Length + 1}:attempt-admission" : replay.LastStepPath;
        if (restored.StreamVersion != replay.StreamVersion || restored.Status != replay.Status ||
            restored.OutcomeName != replay.OutcomeName || restored.IsTerminal != terminal ||
            restored.LastStepPath != cursor || (saved == null && events.Count != 1))
            throw new InvalidDataException($"Unexpected recovery at {events.Count}, path [{restored.LastStepPath}] expected [{cursor}]");

        var state = new State();
        bool issued = false;
        if (saved != null)
        {
            if (saved.StreamVersion.Value != events.Count || saved.Status != replay.Status ||
                (await store.LoadTailAsync(stream, saved.StreamVersion, token)).Count != 0)
                throw new InvalidDataException("Checkpoint disagrees with journal");
            using var envelope = JsonDocument.Parse(saved.Payload);
            var root = envelope.RootElement;
            state = JsonSerializer.Deserialize<State>(root.GetProperty("statePayload").GetBytesFromBase64())!;
            issued = root.GetProperty("fibers")[0].GetProperty("attemptInFlight").GetBoolean();
        }
        int[] actual = [events.Count, state.Value, terminal ? 1 : 0, issued ? 1 : 0, .. visits];
        var prediction = await Query(writes);
        if (!prediction.SequenceEqual(actual))
            throw new InvalidDataException($"Lean {string.Join(',', prediction)} vs provider {string.Join(',', actual)} for {JsonSerializer.Serialize(writes)}");

        var expected = new List<string> { nameof(WorkflowStartedEvent) };
        foreach (var write in writes.Where(w => w.Result is 1 or 3))
        {
            if (write.Version != expected.Count) throw new InvalidDataException("Gap in committed stream");
            if (write.Code == -1) expected.AddRange([nameof(WorkflowCompletedEvent), nameof(WorkflowTerminalEvent)]);
            else expected.Add(write.Code == 0 ? nameof(WorkflowExecutionPositionChangedEvent) : nameof(WorkflowStepCompletedEvent));
        }
        if (!events.Select(e => e.GetType().Name).SequenceEqual(expected) ||
            events.Any(e => !e.InstanceId.Equals(id)) ||
            (terminal && (restored.Status != WorkflowInstanceStatus.Completed || restored.OutcomeName != "finished" ||
                !visits.SequenceEqual([1, 2, 3]) || state.Value != 123)))
            throw new InvalidDataException("Unexpected journal, terminal result or business state");

        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            saved,
            Journal = events.Select(WorkflowEventCodec.Serialize).ToArray()
        })));
        return digest;
    }

    internal async Task FinishAsync(Worker worker, IWorkflowEventStore store, InstanceId id,
        List<Write> writes, IEnumerable<Attempt> attempts, int duplicate)
    {
        var before = await CheckAsync(store, id, writes, true);
        var count = worker.Attempts.Count;
        await worker.DriveAsync(id, token);
        if (worker.Attempts.Count != count || before != await CheckAsync(store, id, writes, true))
            throw new InvalidDataException("Terminal redispatch changed history");
        var calls = attempts.ToArray();
        if (calls.Select(a => a.Operation).Distinct().Count() != 3 || calls.Any(a => a.Number != 1) ||
            calls.Length != (duplicate == 0 ? 3 : 4))
            throw new InvalidDataException("Unexpected physical attempts");
        foreach (int visit in new[] { 1, 2, 3 })
        {
            var group = calls.Where(a => a.Visit == visit).ToArray();
            if (group.Length != (visit == duplicate ? 2 : 1) || group.Select(a => a.Operation).Distinct().Count() != 1)
                throw new InvalidDataException($"Visit {visit} lost operation identity");
        }

        var stale = writes.FindIndex(w => w.Result == 0);
        var corrupted = writes.ToArray();
        if (stale >= 0) corrupted[stale] = corrupted[stale] with { Result = 1 };
        else corrupted = [.. corrupted, corrupted[^1] with { Result = 1 }];
        if (await Query(corrupted) is not [-1] ||
            await Query(writes.Select(w => w.Code == 2 ? w with { Code = 1 } : w)) is not [-1] ||
            await Query(writes.Where(w => w.Code != 2)) is not [-1])
            throw new InvalidDataException("Lean accepted an invalid commitment history");
    }
}
