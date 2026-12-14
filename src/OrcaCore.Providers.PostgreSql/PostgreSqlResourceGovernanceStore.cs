using OrcaCore.Abstractions.Ids;
using Npgsql;
using NpgsqlTypes;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Providers.PostgreSql;

/// <summary>
/// Persists one serialized resource-governance aggregate stream per partition.
/// </summary>
internal sealed class PostgreSqlResourceGovernanceStore(NpgsqlDataSource dataSource)
    : ICheckpointGuardedResourceGovernanceStore
{
    private readonly SemaphoreSlim initializeGate = new(1, 1);
    private int initialized;

    internal Task InitializeAsync(CancellationToken cancellationToken) =>
        EnsureInitializedAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<ResourceGovernanceHead> LoadLatestAsync(
        ResourceGovernancePartitionId partitionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(partitionId);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select s.version, r.sequence, r.format_id, r.payload, r.checksum, a.payload
            from orcacore_resource_governance_streams s
            left join lateral (
                select sequence, format_id, payload, checksum
                from orcacore_resource_governance_records
                where partition_id = s.partition_id
                order by sequence desc
                limit 1
            ) r on true
            left join orcacore_resource_governance_records a
              on r.format_id = @shared and a.partition_id = s.partition_id
             and a.sequence = r.sequence - ((r.sequence - 1) % @group_size)
             and a.format_id = @full
            where s.partition_id = @partition_id
            """, connection);
        command.Parameters.AddWithValue("partition_id", NpgsqlDbType.Text, partitionId.Value);
        command.Parameters.AddWithValue("shared", PostgreSqlGovernancePayload.Shared);
        command.Parameters.AddWithValue("full", ResourceGovernanceRecord.V1Format);
        command.Parameters.AddWithValue("group_size", PostgreSqlGovernancePayload.GroupSize);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return ResourceGovernanceHead.Create(partitionId, 0, null);
        }

        return ResourceGovernanceHead.Create(
            partitionId, reader.GetInt64(0), reader.IsDBNull(1) ? null :
                ReadRecord(reader, reader.IsDBNull(5) ? null : reader.GetFieldValue<byte[]>(5)));
    }

    /// <inheritdoc />
    public async ValueTask<ResourceGovernanceStream> LoadAsync(
        ResourceGovernancePartitionId partitionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(partitionId);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await dataSource
            .OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select s.version, r.sequence, r.format_id, r.payload, r.checksum
            from orcacore_resource_governance_streams s
            left join orcacore_resource_governance_records r on r.partition_id = s.partition_id
            where s.partition_id = @partition_id
            order by r.sequence
            """,
            connection);
        command.Parameters.AddWithValue("partition_id", NpgsqlDbType.Text, partitionId.Value);
        long version = 0;
        byte[]? anchor = null;
        var records = new List<ResourceGovernanceRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            version = reader.GetInt64(0);
            if (reader.IsDBNull(1)) continue;
            var record = ReadRecord(reader, anchor);
            if (PostgreSqlGovernancePayload.Anchor(record.Sequence) == record.Sequence)
                anchor = record.Payload.ToArray();
            records.Add(record);
        }

        return ResourceGovernanceStream.Create(version, records);
    }

    private static ResourceGovernanceRecord ReadRecord(NpgsqlDataReader reader, byte[]? anchor) =>
        PostgreSqlGovernancePayload.Decode(
            reader.GetInt64(1), reader.GetString(2), reader.GetFieldValue<byte[]>(3), reader.GetString(4), anchor);

    /// <inheritdoc />
    public ValueTask<ResourceGovernanceAppendResult> AppendAsync(
        ResourceGovernancePartitionId partitionId,
        long expectedVersion,
        IReadOnlyList<ResourceGovernanceRecord> records,
        CancellationToken cancellationToken = default) =>
        AppendIfCurrentAsync(partitionId, expectedVersion, records, new Dictionary<InstanceId, long>(), cancellationToken);

    public ValueTask<ResourceGovernanceAppendResult> AppendIfCurrentAsync(
        ResourceGovernancePartitionId partitionId, long expectedVersion, IReadOnlyList<ResourceGovernanceRecord> records,
        IReadOnlyDictionary<InstanceId, long> checkpoints, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checkpoints);
        return AppendGuardedAsync(partitionId, expectedVersion, records, checkpoints, null, cancellationToken);
    }

    public ValueTask<ResourceGovernanceAppendResult> AppendIfWorkflowHeadCurrentAsync(
        ResourceGovernancePartitionId partitionId, long expectedVersion, IReadOnlyList<ResourceGovernanceRecord> records,
        InstanceId instanceId, long workflowVersion, CancellationToken cancellationToken = default) =>
        AppendGuardedAsync(partitionId, expectedVersion, records, null, (instanceId, workflowVersion), cancellationToken);

    private async ValueTask<ResourceGovernanceAppendResult> AppendGuardedAsync(
        ResourceGovernancePartitionId partitionId, long expectedVersion, IReadOnlyList<ResourceGovernanceRecord> records,
        IReadOnlyDictionary<InstanceId, long>? checkpoints, (InstanceId Instance, long Version)? workflowHead,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(partitionId);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedVersion);
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            throw new ArgumentException("A governance append batch cannot be empty.", nameof(records));
        }

        var copied = records.ToArray();
        if (copied.Any(record => record is null))
        {
            throw new ArgumentException("A governance append batch cannot contain null.", nameof(records));
        }

        for (var index = 0; index < copied.Length; index++)
        {
            if (copied[index].Sequence != expectedVersion + index + 1L)
            {
                throw new ArgumentException(
                    "A governance append batch must be consecutive after its expected version.",
                    nameof(records));
            }
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await dataSource
            .OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        await using (var ensureHead = new NpgsqlCommand(
                         """
                         insert into orcacore_resource_governance_streams (partition_id, version)
                         values (@partition_id, 0)
                         on conflict (partition_id) do nothing
                         """,
                         connection,
                         transaction))
        {
            ensureHead.Parameters.AddWithValue(
                "partition_id",
                NpgsqlDbType.Text,
                partitionId.Value);
            await ensureHead.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        long actualVersion;
        byte[]? anchor;
        var anchorSequence = PostgreSqlGovernancePayload.Anchor(copied[0].Sequence);
        await using (var lockHead = new NpgsqlCommand(
                         """
                         select version, (
                             select payload from orcacore_resource_governance_records
                             where partition_id = @partition_id and sequence = @anchor and format_id = @full
                         )
                         from orcacore_resource_governance_streams
                         where partition_id = @partition_id
                         for update
                         """,
                         connection,
                         transaction))
        {
            lockHead.Parameters.AddWithValue(
                "partition_id",
                NpgsqlDbType.Text,
                partitionId.Value);
            lockHead.Parameters.AddWithValue("anchor", anchorSequence);
            lockHead.Parameters.AddWithValue("full", ResourceGovernanceRecord.V1Format);
            await using var reader = await lockHead.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("Missing governance stream head.");
            actualVersion = reader.GetInt64(0);
            anchor = reader.IsDBNull(1) ? null : reader.GetFieldValue<byte[]>(1);
        }

        if (actualVersion != expectedVersion)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ResourceGovernanceAppendResult.Conflict(actualVersion);
        }

        if (checkpoints is not null)
        {
            foreach (var (instance, version) in checkpoints.OrderBy(pair => pair.Key.Value))
            {
                await using var check = new NpgsqlCommand(
                    "select stream_version from orcacore_checkpoints where instance_id = @id for share", connection, transaction);
                check.Parameters.AddWithValue("id", instance.Value);
                if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long current || current != version)
                    return new ResourceGovernanceAppendResult.Conflict(actualVersion);
            }
        }

        if (workflowHead is { } head)
        {
            // Workflow appends update this row in the same transaction as their journal facts.
            await using var check = new NpgsqlCommand(
                "select stream_version from orcacore_stream_heads where instance_id = @id for share", connection, transaction);
            check.Parameters.AddWithValue("id", head.Instance.Value);
            if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long current || current != head.Version)
                return new ResourceGovernanceAppendResult.Conflict(actualVersion);
        }

        foreach (var record in copied)
        {
            await using var insert = new NpgsqlCommand(
                """
                insert into orcacore_resource_governance_records
                    (partition_id, sequence, format_id, payload, checksum)
                values
                    (@partition_id, @sequence, @format_id, @payload, @checksum)
                """,
                connection,
                transaction);
            insert.Parameters.AddWithValue("partition_id", NpgsqlDbType.Text, partitionId.Value);
            insert.Parameters.AddWithValue("sequence", NpgsqlDbType.Bigint, record.Sequence);
            var payload = record.Payload;
            byte[]? packed = null;
            if (PostgreSqlGovernancePayload.Anchor(record.Sequence) == record.Sequence)
                anchor = payload.ToArray();
            else if (anchor is not null)
                packed = PostgreSqlGovernancePayload.Pack(anchor, payload.Span);
            insert.Parameters.AddWithValue("format_id", NpgsqlDbType.Text,
                packed is null ? record.FormatId : PostgreSqlGovernancePayload.Shared);
            insert.Parameters.AddWithValue("payload", NpgsqlDbType.Bytea, packed is null ? payload : packed.AsMemory());
            insert.Parameters.AddWithValue("checksum", NpgsqlDbType.Text, record.Checksum);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var committedVersion = expectedVersion + copied.Length;
        await using (var updateHead = new NpgsqlCommand(
                         """
                         update orcacore_resource_governance_streams
                         set version = @version
                         where partition_id = @partition_id
                         """,
                         connection,
                         transaction))
        {
            updateHead.Parameters.AddWithValue("version", NpgsqlDbType.Bigint, committedVersion);
            updateHead.Parameters.AddWithValue(
                "partition_id",
                NpgsqlDbType.Text,
                partitionId.Value);
            await updateHead.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ResourceGovernanceAppendResult.Committed(committedVersion);
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref initialized) != 0)
        {
            return;
        }

        await initializeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref initialized) != 0)
            {
                return;
            }

            await using var connection = await dataSource
                .OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                create table if not exists orcacore_resource_governance_streams (
                    partition_id text primary key,
                    version bigint not null check (version >= 0)
                );

                create table if not exists orcacore_resource_governance_records (
                    partition_id text not null references orcacore_resource_governance_streams(partition_id)
                        on delete cascade,
                    sequence bigint not null check (sequence > 0),
                    format_id text not null,
                    payload bytea not null,
                    checksum text not null,
                    primary key (partition_id, sequence)
                );
                """,
                connection);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref initialized, 1);
        }
        finally
        {
            initializeGate.Release();
        }
    }
}
