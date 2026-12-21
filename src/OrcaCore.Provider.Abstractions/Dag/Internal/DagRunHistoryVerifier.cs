using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Serialization;

namespace OrcaCore.Abstractions.Providers.Dag.Internal;

internal enum DagVerificationStatus
{
    Verified,
    ProjectionMismatch,
    UnverifiableHistory,
    ConflictingEvidence
}

internal sealed record DagVerificationReport(Guid RunId, DagVerificationStatus Status, string Reason,
    long? Version = null, string? Plan = null);

// Read the receipt with a left join. A missing receipt must not hide the corresponding version.
internal sealed record DagHistoryRow(long Version, Guid OperationId, string Kind, int Format, byte[] Payload,
    string Checksum, DateTimeOffset At, string Fingerprint, long ResultVersion, byte[] ReceiptPayload);

// Linked into opt-in maintenance builds only. The provider owns isolation, independent anchors
// and projection reads. Neither the suspect checkpoint nor the node index enters this fold.
internal sealed class DagRunHistoryVerifier : IDisposable
{
    internal const int MaximumEvents = 100_000;
    internal const int MaximumHistoryBytes = 128 * 1024 * 1024;

    private readonly Guid runId;
    private readonly long headVersion;
    private readonly string digest;
    private readonly bool truncateMicroseconds;
    private readonly IncrementalHash history = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly HashSet<Guid> operations = [];
    private long remaining = MaximumHistoryBytes;
    private DagRunRecordV1? pending;
    private string? pendingReceiptHash;
    private string? pendingFingerprint;
    private DagRunSnapshotV1? reduced;
    private byte[]? canonical;
    private DagVerificationReport? result;

    internal DagRunHistoryVerifier(Guid runId, long headVersion, string digest, bool truncateMicroseconds)
    {
        this.runId = runId;
        this.headVersion = headVersion;
        this.digest = digest;
        this.truncateMicroseconds = truncateMicroseconds;
        if (runId == Guid.Empty || headVersion <= 0 || !DagRunStoreRules.LowerHash(digest))
            result = Rejected("invalid-head");
        else if (headVersion > MaximumEvents)
            result = Rejected("history-limit");
    }

    internal DagRunSnapshotV1 Snapshot => canonical is not null ? reduced! : throw new InvalidOperationException();
    internal byte[] CheckpointBytes => canonical?.ToArray() ?? throw new InvalidOperationException();
    internal string HistoryHash => Convert.ToHexStringLower(history.GetCurrentHash());

    internal bool Add(DagHistoryRow row)
    {
        if (result is not null) return false;
        var next = (reduced?.StreamVersion.Value ?? 0) + 1;
        if (row.Version != next || next > headVersion) return Reject("sequence", Math.Min(next, row.Version));
        if (row.Payload is null || row.ReceiptPayload is null) return Reject("missing-payload", next);
        remaining -= row.Payload.LongLength + row.ReceiptPayload.LongLength;
        if (remaining < 0) return Reject("history-limit", next);
        if (row.Format != 1 || DagRunStoreRules.Hash(row.Payload) != row.Checksum)
            return Reject("record-framing", next);
        if (!DagRunStoreRules.LowerHash(row.Fingerprint) || row.ResultVersion < next ||
            row.ResultVersion > headVersion || row.ResultVersion > next + 1)
            return Reject("receipt-coordinate", next);

        try
        {
            var record = DagRunRecordCodecV1.Deserialize(row.Payload);
            if (record.RunId != runId || record.OperationId != row.OperationId ||
                record.StreamVersion.Value != next || RecordKind(row.Payload) != row.Kind ||
                !(truncateMicroseconds ? PostgreSqlTimestamp(record.UpdatedAt) : record.UpdatedAt).EqualsExact(row.At))
                return Reject("record-coordinate", next);

            var receiptHash = DagRunStoreRules.Hash(row.ReceiptPayload);
            if (pending is null)
            {
                if (!operations.Add(record.OperationId)) return Reject("operation-reused", next);
            }
            else if (pending.OperationId != record.OperationId || row.ResultVersion != next ||
                     pendingReceiptHash != receiptHash || pendingFingerprint != row.Fingerprint)
                return Reject("operation-group", next);

            reduced = DagRunStateReducer.Apply(reduced, record);
            if (reduced.Nodes.Count > MaximumEvents) return Reject("node-limit", next);
            if (row.ResultVersion == next)
            {
                DagRunRecordV1[] group = pending is null ? [record] : [pending, record];
                DagRunStoreRules.ValidateGroup(group);
                DagRunStoreRules.RequireClosure(reduced);
                // Admission can mask a malformed Ready node. Validate each affected node at
                // its commit boundary. Only the first fact can change nodes in a valid group.
                foreach (var change in group[0].ChangedNodes)
                    DagRunStoreRules.ValidateCheckpointNode(reduced, change.Ordinal);

                // The original intents may have already been delivered and retired. Bind the
                // retained fingerprint and every derivable field, never invent an empty outbox.
                var receipt = DagRunStoreRules.CommittedReceipt(group, row.Fingerprint);
                if (!ReceiptBytes(receipt).AsSpan().SequenceEqual(row.ReceiptPayload))
                    return Reject("receipt-binding", next);
                pending = null;
                pendingReceiptHash = null;
                pendingFingerprint = null;
            }
            else
            {
                pending = record;
                pendingReceiptHash = receiptHash;
                pendingFingerprint = row.Fingerprint;
            }

            // Fixed width ordered pairs bind the exact record and receipt bytes across pages.
            history.AppendData(Convert.FromHexString(row.Checksum));
            history.AppendData(Convert.FromHexString(receiptHash));
            return true;
        }
        catch (Exception error) when (Malformed(error))
        {
            return Reject("invalid-record-or-transition", next);
        }
    }

    internal DagVerificationReport Complete(long receiptCount)
    {
        if (result is not null) return result;
        var version = reduced?.StreamVersion.Value ?? 0;
        if (reduced is null || version != headVersion || pending is not null)
            return result = Rejected("incomplete-history", version + 1);
        if (receiptCount != operations.Count)
            return result = Rejected("receipt-count");

        try
        {
            var bytes = DagRunStoreRules.CheckpointBytes(reduced);
            if (bytes.Length > MaximumHistoryBytes) return result = Rejected("checkpoint-limit", headVersion);
            if (DagRunStoreRules.Hash(bytes) != digest) return result = Rejected("head-digest", headVersion);
            _ = DagRunStoreRules.ReadCheckpoint(new(1, runId, reduced.StreamVersion,
                DagRunStoreRules.CheckpointContentType, bytes, digest));
            canonical = bytes;
            return result = new(runId, DagVerificationStatus.Verified, "history", headVersion);
        }
        catch (Exception error) when (Malformed(error))
        {
            return result = Rejected("invalid-checkpoint", headVersion);
        }
    }

    internal DagVerificationReport Compare(string evidenceHash, bool checkpointMatches, bool nodesMatch)
    {
        if (result is null) throw new InvalidOperationException("Complete the history first.");
        if (result.Status != DagVerificationStatus.Verified) return result;
        if (!DagRunStoreRules.LowerHash(evidenceHash))
            return new(runId, DagVerificationStatus.ConflictingEvidence, "evidence-hash");
        var key = FormattableString.Invariant(
            $"dag-plan-v1\n{runId:D}\n{headVersion}\n{digest}\n{HistoryHash}\n{evidenceHash}\n");
        var plan = DagRunStoreRules.Hash(Encoding.UTF8.GetBytes(key));
        if (checkpointMatches && nodesMatch)
            return new(runId, DagVerificationStatus.Verified, "matches", headVersion, plan);
        return new(runId, DagVerificationStatus.ProjectionMismatch,
            checkpointMatches ? "nodes" : nodesMatch ? "checkpoint" : "checkpoint-and-nodes", headVersion, plan);
    }

    internal static byte[] ReceiptBytes(DagRunOperationReceipt receipt) =>
        JsonSerializer.SerializeToUtf8Bytes(receipt, DagRunStoreJsonContext.Default.DagRunOperationReceipt);

    internal static string RecordKind(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.GetProperty("kind").GetString()!;
    }

    internal static bool Malformed(Exception error) => error is InvalidDataException or JsonException or
        ArgumentException or InvalidOperationException or OverflowException or FormatException or
        KeyNotFoundException or NullReferenceException;

    internal static DateTimeOffset PostgreSqlTimestamp(DateTimeOffset utc)
    {
        // Npgsql stores whole microseconds relative to the PostgreSQL epoch.
        var epoch = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return utc.AddTicks(-((utc - epoch).Ticks % TimeSpan.TicksPerMicrosecond));
    }

    private bool Reject(string reason, long version)
    {
        result = Rejected(reason, version);
        return false;
    }

    private DagVerificationReport Rejected(string reason, long? version = null) =>
        new(runId, DagVerificationStatus.UnverifiableHistory, reason, version);

    public void Dispose() => history.Dispose();
}
