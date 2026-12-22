using System.Diagnostics;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting;

sealed class ContinuationMeter : IWorkflowOutboxStore, IGroupedContinuationClaims
{
    private readonly IWorkflowOutboxStore inner;
    private readonly DurableEngineHostOptions limits;
    private readonly Lock gate = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<(OutboxRecordId Id, int Attempt)> attempts = [];
    private readonly Dictionary<(OutboxRecordId Id, int Attempt), Guid> held = [];
    private readonly HashSet<Guid> streams = [];
    private readonly HashSet<OutboxRecordId> records = [];
    private readonly HashSet<OutboxRecordId> dispatched = [];
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool outputsComplete;
    private readonly List<object> reads = [];
    private readonly List<double> ages = [];
    private Exception? failure;
    private int peakRows, peakStreams, extras, marks, releases, tagged, targeted;
    private int firstHeads, firstSlots;

    internal ContinuationMeter(IWorkflowOutboxStore store, DurableEngineHostOptions options)
    {
        if (store is not IGroupedContinuationClaims)
            throw new InvalidOperationException("This store cannot negotiate continuation grouping.");
        inner = store;
        limits = options;
    }

    // Let concurrent starts enqueue their own signals before the first selection.
    internal void Open() => ready.TrySetResult();

    // A release completes an attempt, but its record still needs redelivery. Keep the
    // host alive until a fresh read observes no work and all seen records have dispatched.
    internal Task WaitForDrainAsync(CancellationToken token)
    {
        outputsComplete = true;
        return drained.Task.WaitAsync(token);
    }

    public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int count, CancellationToken token)
    {
        var rows = await inner.ClaimAsync(count, token);
        Observe(null, rows, 0);
        return rows;
    }

    public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
    {
        if (request.KindSelector?.Include?.Contains(OutboxKinds.Continue) == true)
            await ready.Task.WaitAsync(token);
        var afterOutputs = outputsComplete;
        var start = Stopwatch.GetTimestamp();
        var rows = await inner.ClaimAsync(request, token);
        Observe(request, rows, Stopwatch.GetElapsedTime(start).TotalMilliseconds, afterOutputs);
        return rows;
    }

    private void Observe(OutboxClaimRequest? request, IReadOnlyList<OutboxWrite> rows, double elapsedMs, bool afterOutputs = false)
    {
        lock (gate)
        {
            // Hosted services can catch exceptions. Retain violations for the final verdict
            // and always give the scheduler its original rows to settle.
            try
            {
                if (request?.KindSelector?.Include?.Contains(OutboxKinds.Continue) != true)
                {
                    if (rows.Any(r => r.Kind == OutboxKinds.Continue))
                        throw new InvalidDataException("A continuation escaped the worker selection path.");
                    return;
                }
                var budget = request.Grouping ?? throw new InvalidDataException("Missing negotiated budget.");
                budget.Validate(request);
                if (request.MaxCount > limits.ContinuationMaxRecordsPerClaim ||
                    budget.Workers > limits.ContinuationWorkerConcurrency ||
                    budget.PerInstance != limits.ContinuationMaxRecordsPerInstance ||
                    budget.Extras > limits.ContinuationExtraRecordLimit || rows.Count > request.MaxCount)
                    throw new InvalidDataException("Read or reservation exceeds host limits.");

                Dictionary<Guid, int> counts = [];
                foreach (var row in rows)
                {
                    var signal = DurableContinuationSignal.Deserialize(row.Payload);
                    var key = signal.InstanceId.Value;
                    if (row.ClaimedStreamId.HasValue) tagged++;
                    if (row.WorkerInstanceId.HasValue) targeted++;
                    if (row.Kind != OutboxKinds.Continue || key == Guid.Empty || row.ClaimedStreamId != key ||
                        row.WorkerInstanceId != key || row.WorkerWriterKey != null || row.DispatchAttempt <= 0 ||
                        row.OutboxRecordId.Value == Guid.Empty || !attempts.Add((row.OutboxRecordId, row.DispatchAttempt)))
                        throw new InvalidDataException("Invalid continuation identity or duplicate attempt.");
                    held.Add((row.OutboxRecordId, row.DispatchAttempt), key);
                    records.Add(row.OutboxRecordId);
                    streams.Add(key);
                    ages.Add((DateTimeOffset.UtcNow - signal.OccurredAt).TotalMilliseconds);
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
                var extra = rows.Count - counts.Count;
                if (counts.Count > budget.Workers || extra > budget.Extras || counts.Values.Any(v => v > budget.PerInstance))
                    throw new InvalidDataException("Reply exceeds the negotiated stream or extra budget.");
                if (reads.Count == 0)
                {
                    firstHeads = counts.Count;
                    firstSlots = Math.Min(budget.Workers, request.MaxCount);
                }
                extras += extra;
                peakRows = Math.Max(peakRows, held.Count);
                peakStreams = Math.Max(peakStreams, held.Values.Distinct().Count());
                if (peakRows > limits.ContinuationWorkerConcurrency + limits.ContinuationExtraRecordLimit ||
                    peakStreams > limits.ContinuationWorkerConcurrency)
                    throw new InvalidDataException("Outstanding claims exceed pump capacity.");
                reads.Add(new { request.MaxCount, budget, elapsedMs, rows = rows.Count, streams = counts.Count, extra });
                if (afterOutputs && rows.Count == 0 && held.Count == 0 && records.SetEquals(dispatched))
                    drained.TrySetResult();
            }
            catch (Exception error)
            {
                failure ??= error;
                drained.TrySetException(error);
            }
        }
    }

    public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) =>
        inner.GetStateAsync(id, token);

    public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(OutboxRecordId id, CancellationToken token) =>
        inner.GetDispatchSnapshotAsync(id, token);

    public Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token) =>
        SettleAsync(id, attempt, inner.MarkAsync(id, attempt, state, token),
            delivered: state == OutboxRecordState.Dispatched);

    public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) =>
        SettleAsync(id, attempt, inner.MarkPoisonedAsync(id, attempt, code, detail, token));

    public Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token) =>
        SettleAsync(id, attempt, inner.ReleaseAsync(id, attempt, token), release: true);

    private async Task<bool> SettleAsync(OutboxRecordId id, int attempt, Task<bool> result, bool release = false, bool delivered = false)
    {
        var applied = await result;
        lock (gate)
        {
            if (applied && held.Remove((id, attempt)))
            {
                if (delivered) dispatched.Add(id);
                if (release) releases++;
                else marks++;
            }
        }
        return applied;
    }

    // Called only after all hosted services have stopped.
    internal async Task<object> VerifyAsync(Guid[] expected, CancellationToken token)
    {
        if (failure != null) throw new InvalidDataException("Invalid continuation observation.", failure);
        // No other reader competes for these initial signals. Every submitted stream
        // has an eligible head before the gate opens, so an extra cannot displace it.
        if (firstSlots == 0 || firstHeads != Math.Min(expected.Length, firstSlots))
            throw new InvalidDataException("The first claim failed to serve the eligible streams.");
        if (attempts.Count != tagged || attempts.Count != targeted ||
            !streams.SetEquals(expected) || held.Count != 0 || attempts.Count != marks + releases)
            throw new InvalidDataException("Missing workflow or unsettled continuation attempt.");
        if ((limits.ContinuationExtraRecordLimit == 0) != (extras == 0))
            throw new InvalidDataException("Expected extras only in grouped mode.");
        foreach (var id in records)
        {
            if ((await inner.GetStateAsync(id, token)).Value != OutboxRecordState.Dispatched)
                throw new InvalidDataException($"Continuation {id} never dispatched.");
        }
        return new
        {
            requests = reads.Count, rows = attempts.Count, unique = records.Count,
            streams = streams.Count, tagged, targeted, firstSlots, firstHeads, extras, marks, releases, held = held.Count, peakRows, peakStreams,
            ageP95Ms = ages.Order().ElementAt((int)Math.Ceiling(.95 * ages.Count) - 1), reads
        };
    }
}
