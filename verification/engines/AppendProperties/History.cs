using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;

internal enum Op { Single, Pair, ReplayFirst, ReplayLast, Stale, Future }

internal sealed record History(Op[] Steps)
{
    public override string ToString() => string.Join(" -> ", Steps.AsEnumerable());

    public async Task<string?> CheckAsync(IReadOnlyDictionary<string, IWorkflowEventStore> stores,
        bool negativeControl, CancellationToken token)
    {
        var stream = new WorkflowStreamId(InstanceId.Parse(Guid.CreateVersion7().ToString()));
        var expected = new List<WorkflowEvent>();
        var commits = new List<ProviderCommitBatch>();
        // One accepted start establishes a non-empty stream even after shrinking.
        var start = new WorkflowStartedEvent
        {
            InstanceId = stream.InstanceId, EventId = EventId.Create(Guid.NewGuid().ToString()),
            CommandId = CommandId.New(), CausationId = CausationId.New(),
            DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial,
            OccurredAt = DateTimeOffset.UnixEpoch
        };
        var initial = new ProviderCommitBatch
        {
            StreamId = stream, ExpectedVersion = StreamVersion.Empty, Events = [start]
        };
        if (await ApplyAsync(initial, true, "start") is { } failure) return failure;

        foreach (var op in Steps)
        {
            var batch = op switch
            {
                Op.ReplayFirst => commits[0],
                Op.ReplayLast => commits[^1],
                _ => new ProviderCommitBatch
                {
                    StreamId = stream,
                    ExpectedVersion = new StreamVersion(expected.Count + (op switch
                    {
                        Op.Stale when !negativeControl => -1,
                        Op.Future => 1,
                        _ => 0
                    })),
                    Events = Enumerable.Range(expected.Count, op == Op.Pair ? 2 : 1)
                        .Select(i => new WorkflowStepCompletedEvent
                        {
                            InstanceId = stream.InstanceId, EventId = EventId.Create(Guid.NewGuid().ToString()),
                            CommandId = CommandId.New(), CausationId = CausationId.New(),
                            OccurredAt = DateTimeOffset.UnixEpoch.AddSeconds(i), StepPath = $"step-{i}"
                        }).ToArray()
                }
            };
            if (await ApplyAsync(batch, op is Op.Single or Op.Pair, op.ToString()) is { } error) return error;
        }
        return null;

        async Task<string?> ApplyAsync(ProviderCommitBatch batch, bool accept, string operation)
        {
            var before = expected.Count;
            if (accept)
            {
                commits.Add(batch);
                expected.AddRange(batch.Events);
            }
            foreach (var (name, store) in stores)
            {
                token.ThrowIfCancellationRequested();
                var context = $"{name} {operation} at version {before}";
                var result = await store.AppendAsync(batch, token);
                if (accept && (!result.IsSuccess || result.Value.NewVersion.Value != expected.Count))
                    return $"{context}: expected commit at version {expected.Count}";
                if (!accept && (!result.IsFailure || result.Error is not WorkflowConcurrencyException))
                    return $"{context}: expected concurrency conflict";
                var all = await store.LoadTailAsync(stream, StreamVersion.Empty, token);
                if (!expected.SequenceEqual(all)) return $"{context}: committed history differs";
                var suffix = await store.LoadTailAsync(stream, new StreamVersion(before), token);
                if (!expected.Skip(before).SequenceEqual(suffix)) return $"{context}: wrong tail at old head";
            }
            return null;
        }
    }
}
