using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using OrcaCore.Abstractions.Serialization;

namespace OrcaCore.Providers.InMemory;

// In-process development harness only. No provider port or attachable process.
// Keep opaque bytes instead of references to mutable dictionaries, records or outbox payloads.
internal sealed class DagVerificationImage
{
    private readonly byte[] evidence;

    internal DagVerificationImage(byte[] bytes) => evidence = bytes.ToArray();

    internal bool Matches(byte[] observed) => evidence.AsSpan().SequenceEqual(observed);
}

internal sealed record DagLiveEvidence(Guid Store, long CreationSequence, DagRunSnapshotV1 Header,
    string CheckpointDigest, string HistoryHash, long Fence, Guid? ActiveRequest, DateTimeOffset LastOperationalAt,
    bool IsStuck, DagRunOperationReceipt[] Receipts, KeyValuePair<Guid, DagRunLeaseRow>[] Requests,
    KeyValuePair<Guid, DagRunObserverRow>[] Observers, KeyValuePair<OutboxRecordId, StoredOutboxRecord>[] Outbox,
    DagRepairInventory Inventory);

[JsonSerializable(typeof(DagLiveEvidence))]
internal sealed partial class DagLiveEvidenceJsonContext : JsonSerializerContext;

internal sealed partial class InMemoryWorkflowProvider
{
    internal TimeSpan DagVerificationTimeout { get; init; } = TimeSpan.FromSeconds(10);

    // Capture while the original projection and independent evidence are still known good.
    internal DagVerificationImage CaptureDagVerificationImage(Guid runId)
    {
        var report = InspectDagHistory(runId, null, out var evidence);
        if (report.Status != DagVerificationStatus.Verified)
            throw new InvalidDataException("Cannot establish a verified DAG baseline: " + report.Reason);
        return new(evidence);
    }

    internal DagVerificationReport VerifyDagHistory(Guid runId, DagVerificationImage? image)
    {
        if (image is null) return new(runId, DagVerificationStatus.ConflictingEvidence, "missing-image");
        return InspectDagHistory(runId, image, out _);
    }

    private DagVerificationReport InspectDagHistory(Guid runId, DagVerificationImage? image, out byte[] evidence,
        string? applyPlan = null)
    {
        var started = Stopwatch.GetTimestamp();
        var remaining = DagVerificationTimeout - Stopwatch.GetElapsedTime(started);
        evidence = [];
        if (remaining <= TimeSpan.Zero || !gate.TryEnter(remaining))
            return new(runId, DagVerificationStatus.UnverifiableHistory, "verification-timeout");
        try
        {
            return InspectDagHistoryLocked(runId, image, started, out evidence, applyPlan);
        }
        finally
        {
            gate.Exit();
        }
    }

    private DagVerificationReport InspectDagHistoryLocked(Guid runId, DagVerificationImage? image,
        long started, out byte[] evidence, string? applyPlan = null)
    {
        bool Expired() => Stopwatch.GetElapsedTime(started) >= DagVerificationTimeout;
        const int maxRows = DagRunHistoryVerifier.MaximumEvents;
        const int maxBytes = DagRunHistoryVerifier.MaximumHistoryBytes;
        evidence = [];
        if (Expired()) return new(runId, DagVerificationStatus.UnverifiableHistory, "verification-timeout");
        if (!dagRuns.TryGetValue(runId, out var run) || run.Checkpoint is not { } checkpoint ||
            run.Snapshot is not { } snapshot || checkpoint.RunId != runId || snapshot.RunId != runId ||
            checkpoint.StreamVersion != snapshot.StreamVersion || run.CreationSequence <= 0 ||
            checkpoint.Version != 1 || checkpoint.ContentType != DagRunStoreRules.CheckpointContentType)
            return new(runId, DagVerificationStatus.UnverifiableHistory, "invalid-head");

        // This development store has no per-run outbox or start-key index. Bound the total
        // scan under its gate as well as the retained state of the particular run.
        if (dispatchEvidenceIncomplete || dagRuns.Count > maxRows || outbox.Count > maxRows ||
            run.NewRecords.Count > maxRows ||
            run.Operations.Count > maxRows || run.Requests.Count > maxRows || run.Observers.Count > maxRows ||
            snapshot.Nodes.Count > maxRows)
            return new(runId, DagVerificationStatus.UnverifiableHistory, "verification-limit");

        long? current = null;
        try
        {
            using var fold = new DagRunHistoryVerifier(runId, checkpoint.StreamVersion.Value, checkpoint.Sha256, false);
            foreach (var record in run.NewRecords)
            {
                current = record.StreamVersion.Value;
                if (Expired())
                    return new(runId, DagVerificationStatus.UnverifiableHistory, "verification-timeout", current);
                if (!run.Operations.TryGetValue(record.OperationId, out var receipt))
                    return new(runId, DagVerificationStatus.UnverifiableHistory, "missing-receipt", current);
                var payload = DagRunRecordCodecV1.Serialize(record);
                if (!fold.Add(new(current.Value, record.OperationId, DagRunHistoryVerifier.RecordKind(payload),
                    record.Version, payload, DagRunStoreRules.Hash(payload), record.UpdatedAt,
                    receipt.OperationFingerprint, receipt.ResultVersion, DagRunHistoryVerifier.ReceiptBytes(receipt))))
                    break;
            }

            var history = fold.Complete(run.Operations.Count);
            if (history.Status != DagVerificationStatus.Verified) return history;
            current = null;
            var header = snapshot with { Nodes = [] };
            if (!DagRunStoreRules.CheckpointBytes(header).AsSpan()
                    .SequenceEqual(DagRunStoreRules.CheckpointBytes(fold.Snapshot with { Nodes = [] })))
                return new(runId, DagVerificationStatus.UnverifiableHistory, "snapshot-header");
            if (streams.ContainsKey(new WorkflowStreamId(InstanceId.Parse(runId.ToString("D")))) ||
                dagRuns.Any(pair => pair.Key != runId &&
                    (pair.Value.Snapshot.StartKey == snapshot.StartKey ||
                     pair.Value.CreationSequence == run.CreationSequence)))
                return new(runId, DagVerificationStatus.ConflictingEvidence, "identity-conflict");

            var inventory = CaptureDagInventory(fold.Snapshot, started, out var children, out var coordinates);
            if (inventory is null)
                return new(runId, DagVerificationStatus.ConflictingEvidence, "child-inventory");
            var delivery = outbox.Where(p => p.Value.Write.DagRunOwner == runId || p.Value.InstanceId.Value == runId ||
                    coordinates.Contains(p.Value.InstanceId.Value))
                .OrderBy(p => p.Key.Value).ToArray();
            var observed = checkpoint.Payload;
            if (observed.Length > maxBytes || delivery.Sum(p => p.Value.Write.Payload.LongLength) > maxBytes)
                return new(runId, DagVerificationStatus.UnverifiableHistory, "verification-limit");
            var live = new DagLiveEvidence(incarnation, run.CreationSequence, header,
                checkpoint.Sha256, fold.HistoryHash, run.Fence, run.ActiveRequest, run.LastOperationalAt, run.IsStuck,
                run.Operations.Values.OrderBy(r => r.OperationId).ToArray(),
                run.Requests.OrderBy(p => p.Key).ToArray(), run.Observers.OrderBy(p => p.Key).ToArray(), delivery, inventory);
            evidence = JsonSerializer.SerializeToUtf8Bytes(live, DagLiveEvidenceJsonContext.Default.DagLiveEvidence);
            if (evidence.Length > maxBytes)
                return new(runId, DagVerificationStatus.UnverifiableHistory, "verification-limit");
            if (image is not null && !image.Matches(evidence))
                return new(runId, DagVerificationStatus.ConflictingEvidence, "image-mismatch");

            var materialized = DagRunStoreRules.CheckpointBytes(snapshot);
            if (materialized.Length > maxBytes)
                return new(runId, DagVerificationStatus.UnverifiableHistory, "verification-limit");
            var canonical = fold.CheckpointBytes;
            var identity = DagRunStoreRules.Hash(evidence) + DagRunStoreRules.Hash(observed) +
                           DagRunStoreRules.Hash(materialized);
            var report = fold.Compare(DagRunStoreRules.Hash(Encoding.ASCII.GetBytes(identity)),
                observed.AsSpan().SequenceEqual(canonical), materialized.AsSpan().SequenceEqual(canonical));
            if (Expired()) return new(runId, DagVerificationStatus.UnverifiableHistory, "verification-timeout");
            return applyPlan is null ? report : ApplyDagRepairLocked(run, fold, live, children, report, image!,
                applyPlan, started);
        }
        catch (Exception error) when (error is NotSupportedException || DagRunHistoryVerifier.Malformed(error))
        {
            return new(runId, DagVerificationStatus.UnverifiableHistory, "invalid-evidence", current);
        }
    }
}
