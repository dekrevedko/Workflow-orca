using System.Reflection;
using FsCheck.Fluent;
using OrcaCore;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Verification;

var traces = Arb.From(
    from count in Gen.Elements(0, 1, 127, 128, 129, 255, 256, 257, 400)
    from seed in Gen.Choose(1, 100000)
    select new Page(count, seed),
    p => p.Count > 2 ? [new Page(2, p.Seed)] : Array.Empty<Page>());
return TraceRunner.Run(args, "checkpoint discovery", traces, CompareAsync, "Control swaps checkpoint identities");

static async Task<string?> CompareAsync(Page p, bool control)
{
    var store = DispatchProxy.Create<IWorkflowEventStore, Reader>();
    var probe = (Reader)store;
    var rng = new Random(p.Seed);
    var rows = Enumerable.Range(0, p.Count).Select(i => new WorkflowProjectionSnapshot
    {
        InstanceId = InstanceId.Parse(new Guid(i + 1, 0, 0, new byte[8]).ToString()),
        DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial,
        CreatedAt = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch,
        Status = i % 2 == 0 ? WorkflowInstanceStatus.Completed : WorkflowInstanceStatus.Running
    }).ToArray();
    rng.Shuffle(rows);
    for (int i = 0; i < rows.Length; i++)
        if (i < 2 || rng.Next(4) != 0)
            probe.Map.Add(rows[i].InstanceId, new(rows[i].InstanceId, new StreamVersion(i + 1), "test", BitConverter.GetBytes(i)));

    async Task<List<(InstanceId, long)>> ScanAsync(Func<InstanceId[], CancellationToken, Task<CheckpointWrite[]>>? fetch)
    {
        var result = new List<(InstanceId, long)>();
        await foreach (var (workflow, saved) in LeaseCheckpointReader.ReadAsync(store, rows, fetch, default))
        {
            if (!workflow.InstanceId.Equals(saved.InstanceId)) throw new InvalidDataException("Wrong owner");
            result.Add((workflow.InstanceId, saved.StreamVersion.Value));
        }
        return result;
    }

    var individual = await ScanAsync(null);
    var decorated = await ScanAsync(new Reader().FetchAsync);
    if (probe.Singles != 2 * rows.Length || !individual.SequenceEqual(decorated))
        return "bypassed decorated store";
    probe.Corrupt = control;
    var actual = await ScanAsync(probe.FetchAsync);
    if (!probe.Pages.SequenceEqual(rows.Chunk(128).Select(chunk => chunk.Length)) || probe.Singles != 2 * rows.Length)
        return "wrong batch routing";
    if (!individual.SequenceEqual(actual)) return "checkpoint identity mismatch";
    if (actual.Count != probe.Map.Count) return "lost rows";
    using var cancel = new CancellationTokenSource();
    cancel.Cancel();
    try
    {
        await foreach (var _ in LeaseCheckpointReader.ReadAsync(store, rows, probe.FetchAsync, cancel.Token)) { }
        if (rows.Length != 0) return "ignored cancellation";
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    return null;
}

internal sealed record Page(int Count, int Seed);

internal class Reader : DispatchProxy
{
    internal Dictionary<InstanceId, CheckpointWrite> Map { get; } = [];
    internal List<int> Pages { get; } = [];
    internal int Singles;
    internal bool Corrupt;

    internal Task<CheckpointWrite[]> FetchAsync(InstanceId[] ids, CancellationToken token)
    {
        Pages.Add(ids.Length);
        var values = ids.Where(Map.ContainsKey).Reverse().Select(i => Map[i]).ToArray();
        if (Corrupt && values.Length > 1)
        {
            var first = values[0].InstanceId;
            values[0] = values[0] with { InstanceId = values[1].InstanceId };
            values[1] = values[1] with { InstanceId = first };
        }
        return Task.FromResult(values);
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name != nameof(IWorkflowEventStore.LoadCheckpointAsync)) throw new NotSupportedException();
        Singles++;
        return Task.FromResult(Map.TryGetValue((InstanceId)args![0]!, out var saved)
            ? Option<CheckpointWrite>.Some(saved) : Option<CheckpointWrite>.None);
    }
}
