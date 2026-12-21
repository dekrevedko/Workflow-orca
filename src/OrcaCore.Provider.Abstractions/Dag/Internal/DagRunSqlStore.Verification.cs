using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using OrcaCore.Abstractions.Durable.Dag;

namespace OrcaCore.Abstractions.Providers.Dag.Internal;

internal sealed partial class DagRunSqlStore
{
    private const int VerificationPageSize = 128;

    internal async Task<DagVerificationReport> VerifyAsync(Guid incarnation, Guid runId, long version,
        string digest, CancellationToken cancellationToken)
    {
        if (incarnation == Guid.Empty || runId == Guid.Empty || version is < 1 or > DagRunHistoryVerifier.MaximumEvents)
            return new(runId, DagVerificationStatus.UnverifiableHistory, "invalid-target");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        var token = budget.Token;
        // Bypass OpenAsync: the normal SQL Server initializer may create schemas or run migrations.
        await using var connection = createConnection();
        await connection.OpenAsync(token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
            sqlServer ? IsolationLevel.Serializable : IsolationLevel.RepeatableRead, token).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction,
            sqlServer ? "set lock_timeout 5000" : "set transaction read only; set local lock_timeout='5s'",
            token).ConfigureAwait(false);
        var report = await VerifyViewAsync(connection, transaction, incarnation, runId, version, digest, token)
            .ConfigureAwait(false);
        await transaction.RollbackAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return report;
    }

    private async Task<DagVerificationReport> VerifyViewAsync(DbConnection connection, DbTransaction transaction,
        Guid incarnation, Guid runId, long version, string digest, CancellationToken token,
        RepairProjection? candidate = null)
    {
        await using (var identity = Command(connection, transaction,
            $"select incarnation,protocol,singleton from {Table("orcacore_execution_store")}"))
        await using (var reader = await identity.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.GetGuid(0) != incarnation ||
                reader.GetInt32(1) != 2 || !reader.GetBoolean(2) || await reader.ReadAsync(token).ConfigureAwait(false))
                return new(runId, DagVerificationStatus.ConflictingEvidence, "store-identity");
        }

        // Check the independent workflow namespace without restoring any workflow or application values.
        var workflow = sqlServer
            ? $"select top (1) 1 from {Table("orcacore_provider_state")} s " +
              "cross apply openjson(json_query(s.payload_json,'strict $.streams')) " +
              "with (instance_id uniqueidentifier 'strict $.instanceId') w " +
              "where s.state_key=N'workflow' and w.instance_id=@runId"
            : $"select 1 from {Table("orcacore_stream_heads")} where instance_id=@runId";
        await using (var collision = Command(connection, transaction, workflow, ("runId", runId)))
        {
            if (await collision.ExecuteScalarAsync(token).ConfigureAwait(false) is not null)
                return new(runId, DagVerificationStatus.ConflictingEvidence, "workflow-identity");
        }

        await using (var head = Command(connection, transaction,
            $"select version,checkpoint_sha256 from {Table("dag_runs")} where run_id=@runId", ("runId", runId)))
        await using (var reader = await head.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.GetInt64(0) != version ||
                reader.IsDBNull(1) || reader.GetString(1) != digest)
                return new(runId, DagVerificationStatus.UnverifiableHistory, "untrusted-head");
        }

        var counts = await MeasureViewAsync(connection, transaction, runId, token).ConfigureAwait(false);
        if (counts is null)
            return new(runId, DagVerificationStatus.UnverifiableHistory, "verification-limit");

        using var fold = new DagRunHistoryVerifier(runId, version, digest, !sqlServer);
        var report = await FoldHistoryAsync(connection, transaction, runId, fold, counts, token).ConfigureAwait(false);
        if (report.Status != DagVerificationStatus.Verified) return report;

        using var evidence = new ProjectionEvidence();
        evidence.Add(sqlServer ? "sqlserver-v1" : "postgresql-v1");
        evidence.Add(tablePrefix);
        evidence.Add(incarnation);
        var anchors = await CompareHeadAsync(connection, transaction, fold, evidence, token, candidate).ConfigureAwait(false);
        if (!anchors.Matching)
            return new(runId, DagVerificationStatus.ConflictingEvidence, "run-metadata", version);
        var nodes = await CompareNodesAsync(connection, transaction, fold.Snapshot, counts.Nodes, evidence, token)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (candidate is not null)
        {
            candidate.Snapshot = fold.Snapshot;
            candidate.Payload = fold.CheckpointBytes;
        }
        return fold.Compare(evidence.Finish(), anchors.CheckpointMatches, nodes);
    }

    private sealed record ViewCounts(long Events, long Operations, long Nodes);

    // Check byte lengths on the server before the driver can materialize untrusted text or blobs.
    // Both the preflight and the paged reads run inside the same stable view.
    private async Task<ViewCounts?> MeasureViewAsync(DbConnection connection, DbTransaction transaction,
        Guid runId, CancellationToken token)
    {
        string Totals(int part, string table, params string[] columns)
        {
            var length = sqlServer ? "datalength" : "octet_length";
            var count = sqlServer ? "count_big(*)" : "count(*)";
            var bytes = string.Join("+", columns.Select(c => $"coalesce(cast({length}({c}) as bigint),0)"));
            var limit = DagRunHistoryVerifier.MaximumEvents + 1;
            return $"select {part} as part,{count} as rows_read,cast(coalesce(sum(bytes_read),0) as bigint) as total " +
                   $"from (select {Limit(limit)}{bytes} as bytes_read from {Table(table)} " +
                   $"where run_id=@runId{TailLimit(limit)}) measured";
        }

        var text = string.Join(" union all ",
            Totals(0, "dag_run_events", "record_kind", "payload"),
            Totals(1, "dag_run_operations", "receipt_payload"),
            Totals(2, "dag_runs", "start_key_text", "definition_id", "state", "graph_payload",
                "input_payload", "checkpoint_payload"),
            Totals(3, "dag_run_nodes", "node_id", "binding_payload", "dependencies_payload", "state",
                "input_bytes", "input_contract", "input_codec", "output_bytes", "output_contract", "output_codec",
                "failure_code"));
        await using var command = Command(connection, transaction, text, ("runId", runId));
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var rows = new long[4];
        var bytes = new long[4];
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var part = reader.GetInt32(0);
            rows[part] = reader.GetInt64(1);
            bytes[part] = reader.GetInt64(2);
        }

        if (rows[2] != 1 || rows.Any(count => count > DagRunHistoryVerifier.MaximumEvents) ||
            bytes[0] + bytes[1] > DagRunHistoryVerifier.MaximumHistoryBytes ||
            bytes[2] + bytes[3] > DagRunHistoryVerifier.MaximumHistoryBytes)
            return null;
        return new(rows[0], rows[1], rows[3]);
    }

    private async Task<DagVerificationReport> FoldHistoryAsync(DbConnection connection, DbTransaction transaction,
        Guid runId, DagRunHistoryVerifier fold, ViewCounts counts, CancellationToken token)
    {
        // Do not filter out records beyond the head. A trailing suffix is evidence against this plan.
        long processed = 0;
        while (processed < counts.Events)
        {
            var after = processed == 0 ? "" : "and e.stream_version>@after ";
            await using var command = Command(connection, transaction,
                $"select {Limit(VerificationPageSize)}e.stream_version,e.operation_id,e.record_kind,e.record_version," +
                "e.payload,e.checksum,e.created_at,o.operation_fingerprint,o.result_version,o.receipt_payload " +
                $"from {Table("dag_run_events")} e left join {Table("dag_run_operations")} o " +
                "on e.run_id=o.run_id and e.operation_id=o.operation_id " +
                $"where e.run_id=@runId {after}order by e.stream_version{TailLimit(VerificationPageSize)}",
                ("runId", runId), ("after", processed));
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var before = processed;
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (!fold.Add(new(reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt32(3),
                    reader.GetFieldValue<byte[]>(4), reader.GetString(5),
                    sqlServer ? reader.GetFieldValue<DateTimeOffset>(6) : Timestamp(reader, 6),
                    reader.IsDBNull(7) ? "" : reader.GetString(7), reader.IsDBNull(8) ? 0 : reader.GetInt64(8),
                    reader.IsDBNull(9) ? [] : reader.GetFieldValue<byte[]>(9))))
                    return fold.Complete(counts.Operations);
                processed++;
            }

            if (before == processed || processed > counts.Events)
                return new(runId, DagVerificationStatus.UnverifiableHistory, "history-cardinality");
        }

        return fold.Complete(counts.Operations);
    }

    private const string HeadColumns =
        "run_id,version,checkpoint_sha256,creation_sequence,start_key_digest,start_key_text," +
        "definition_id,definition_version,definition_fingerprint,state,created_at,updated_at,completed_at," +
        "last_progress_at,graph_payload,input_payload,checkpoint_payload,last_operational_at,is_stuck," +
        "owner_id,owner_fence,lease_request_id,lease_granted_at,lease_expires_at,lease_hard_deadline";

    private const string ProjectionNodeColumns = "run_id,ordinal," + NodeColumns;

    private async Task<(bool Matching, bool CheckpointMatches)> CompareHeadAsync(DbConnection connection,
        DbTransaction transaction, DagRunHistoryVerifier fold, ProjectionEvidence evidence, CancellationToken token,
        RepairProjection? candidate)
    {
        var snapshot = fold.Snapshot;
        await using var command = Command(connection, transaction,
            $"select {HeadColumns} from {Table("dag_runs")} where run_id=@runId", ("runId", snapshot.RunId));
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return (false, false);
        var row = evidence.Read(reader);
        if (candidate is not null)
        {
            using var header = new ProjectionEvidence();
            for (var i = 0; i < row.Length; i++)
                if (i != reader.GetOrdinal("checkpoint_payload")) header.Add(row[i]);
            candidate.Header = header.Finish();
        }
        var definition = snapshot.Graph.Definition;
        var matching = row[3] is long and > 0 &&
                       Equals(row[4], DagRunStoreRules.Hash(Encoding.UTF8.GetBytes(snapshot.StartKey.Value))) &&
                       Equals(row[5], snapshot.StartKey.Value) && Equals(row[6], definition.DefinitionId.ToString()) &&
                       Equals(row[7], (long)definition.DefinitionVersion.Value) && Equals(row[8], definition.Fingerprint) &&
                       Equals(row[9], snapshot.State.ToString()) && Matches(row[10], snapshot.CreatedAt) &&
                       Matches(row[11], snapshot.UpdatedAt) && Matches(row[12], snapshot.CompletedAt) &&
                       Matches(row[13], snapshot.UpdatedAt) && Matches(row[14], GraphPayload(snapshot)) &&
                       Matches(row[15], RunInputPayload(snapshot));
        return (matching, Matches(row[16], fold.CheckpointBytes));
    }

    private async Task<bool> CompareNodesAsync(DbConnection connection, DbTransaction transaction,
        DagRunSnapshotV1 snapshot, long count, ProjectionEvidence evidence, CancellationToken token)
    {
        var matches = count == snapshot.Nodes.Count;
        var processed = 0;
        var last = -1;
        while (processed < count)
        {
            var after = processed == 0 ? "" : "and ordinal>@after ";
            await using var command = Command(connection, transaction,
                $"select {Limit(VerificationPageSize)}{ProjectionNodeColumns} from {Table("dag_run_nodes")} " +
                $"where run_id=@runId {after}order by ordinal{TailLimit(VerificationPageSize)}",
                ("runId", snapshot.RunId), ("after", last));
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var before = processed;
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var row = evidence.Read(reader);
                last = (int)row[1];
                if (matches)
                {
                    var expected = NodeParameters(snapshot, processed);
                    for (var i = 0; i < expected.Length; i++)
                        matches &= Matches(row[i], expected[i].Value);
                }

                processed++;
            }

            if (processed == before || processed > count)
                throw new InvalidDataException("Inconsistent DAG node page.");
        }

        return matches;
    }

    private bool Matches(object actual, object? expected) => expected switch
    {
        null => actual is DBNull,
        byte[] bytes => actual is byte[] value && value.AsSpan().SequenceEqual(bytes),
        DateTimeOffset time => sqlServer
            ? actual is DateTimeOffset offset && offset.EqualsExact(time)
            : actual is DateTime utc && utc == DagRunHistoryVerifier.PostgreSqlTimestamp(time).UtcDateTime,
        _ => Equals(actual, expected)
    };

    // Bind the exact observed projection, including nulls, excess rows and damaged bytes. The fixed
    // column order and length-prefixed variable fields keep this separate from the history digest.
    private sealed class ProjectionEvidence : IDisposable
    {
        private readonly SHA256 hash = SHA256.Create();
        private readonly CryptoStream stream;
        private readonly BinaryWriter writer;

        internal ProjectionEvidence()
        {
            stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
            writer = new BinaryWriter(stream, new UTF8Encoding(false, true));
        }

        internal object[] Read(DbDataReader reader)
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            foreach (var value in row) Add(value);
            return row;
        }

        internal void Add(object value)
        {
            writer.Write(value is not DBNull);
            switch (value)
            {
                case DBNull: break;
                case Guid id: writer.Write(id.ToByteArray()); break;
                case int number: writer.Write(number); break;
                case long number: writer.Write(number); break;
                case bool flag: writer.Write(flag); break;
                case string text: writer.Write(text); break;
                case DateTime stamp: writer.Write(stamp.Ticks); break;
                case DateTimeOffset time:
                    writer.Write(time.Ticks);
                    writer.Write(time.Offset.Ticks);
                    break;
                case byte[] bytes:
                    writer.Write(bytes.Length);
                    writer.Write(bytes);
                    break;
                default: throw new InvalidDataException("Unexpected DAG column type.");
            }
        }

        internal string Finish()
        {
            stream.FlushFinalBlock();
            return Convert.ToHexStringLower(hash.Hash!);
        }

        public void Dispose()
        {
            writer.Dispose();
            hash.Dispose();
        }
    }
}
