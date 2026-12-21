using OrcaCore.Abstractions.Providers;
using System.Security.Cryptography;
using Compact = OrcaCore.Providers.PostgreSql.PostgreSqlCompactGovernancePayload;
using OrcaCore.Abstractions.Ids;
using Npgsql;
using NpgsqlTypes;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Providers.PostgreSql;

/// <summary>
/// Persists one serialized resource-governance aggregate stream per partition.
/// </summary>
internal sealed class PostgreSqlResourceGovernanceStore(NpgsqlDataSource dataSource,
    WorkflowCatalogIncarnation? shared = null)
    : ICheckpointGuardedResourceGovernanceStore
{
    private readonly WorkflowCatalogIncarnation incarnation = shared ?? new();
    private readonly SemaphoreSlim initializeGate = new(1, 1);
    private int initialized;

    // Each cache is bounded to one immutable entry. SQL rechecks the actual
    // anchor bytes in the same statement as the selected head, even on a hit.
    private sealed record AnchorSnapshot(byte[] Digest, byte[] Bytes);
    private sealed record HeadSnapshot(byte[] Stored, byte[] Anchor, ResourceGovernanceRecord Record);
    private AnchorSnapshot? lastAnchor;
    private HeadSnapshot? lastHead;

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
        var cached = Volatile.Read(ref lastAnchor);
        await using var command = new NpgsqlCommand(
            """
            select s.version, r.sequence, r.format_id, r.payload, r.checksum, a.format_id,
                   case when a.format_id = @compact and sha256(a.payload) = @digest then null else a.payload end
            from orcacore_resource_governance_streams s
            left join lateral (
                select sequence, format_id, payload, checksum
                from orcacore_resource_governance_records
                where partition_id = s.partition_id
                order by sequence desc
                limit 1
            ) r on true
            left join orcacore_resource_governance_records a
              on a.partition_id = s.partition_id
             and a.sequence = r.sequence - ((r.sequence - 1) % case when r.format_id = @compact
                                                                   then @compact_size else @group_size end)
             and ((r.format_id = @shared and a.format_id = @full)
                  or (r.format_id = @compact and a.format_id = @compact and a.sequence <> r.sequence))
            where s.partition_id = @partition_id
            """, connection);
        command.Parameters.AddWithValue("partition_id", NpgsqlDbType.Text, partitionId.Value);
        command.Parameters.AddWithValue("shared", PostgreSqlGovernancePayload.Shared);
        command.Parameters.AddWithValue("full", ResourceGovernanceRecord.V1Format);
        command.Parameters.AddWithValue("group_size", PostgreSqlGovernancePayload.GroupSize);
        command.Parameters.AddWithValue("compact_size", Compact.GroupSize);
        AddAnchorParameters(command, cached);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return ResourceGovernanceHead.Create(partitionId, 0, null);
        }

        var version = reader.GetInt64(0);
        if (reader.IsDBNull(1)) return ResourceGovernanceHead.Create(partitionId, version, null);
        var anchor = ReadAnchor(reader, 5, cached);
        var sequence = reader.GetInt64(1);
        var format = reader.GetString(2);
        var stored = reader.GetFieldValue<byte[]>(3);
        var checksum = reader.GetString(4);
        var prior = Volatile.Read(ref lastHead);
        if (format == Compact.Format && anchor is not null && prior is not null &&
            ReferenceEquals(prior.Anchor, anchor) && prior.Record.Sequence == sequence &&
            prior.Record.Checksum == checksum && stored.AsSpan().SequenceEqual(prior.Stored))
            return ResourceGovernanceHead.Create(partitionId, version, prior.Record);

        var record = Decode(sequence, format, stored, checksum, anchor);
        var head = ResourceGovernanceHead.Create(partitionId, version, record);
        if (format == Compact.Format && anchor is not null)
            Volatile.Write(ref lastHead, new HeadSnapshot(stored, anchor, record));
        return head;
    }

    private static void AddAnchorParameters(NpgsqlCommand command, AnchorSnapshot? cached)
    {
        command.Parameters.AddWithValue("compact", NpgsqlDbType.Text, Compact.Format);
        command.Parameters.AddWithValue("digest", NpgsqlDbType.Bytea, cached?.Digest ?? []);
    }

    private byte[]? ReadAnchor(NpgsqlDataReader reader, int column, AnchorSnapshot? cached)
    {
        if (reader.IsDBNull(column)) return null;
        if (reader.GetString(column) != Compact.Format) return reader.GetFieldValue<byte[]>(column + 1);
        if (reader.IsDBNull(column + 1))
            return cached?.Bytes ?? throw new InvalidDataException("Missing compact governance anchor.");

        var stored = reader.GetFieldValue<byte[]>(column + 1);
        var bytes = Compact.DecodeAnchor(stored);
        Volatile.Write(ref lastAnchor, new AnchorSnapshot(SHA256.HashData(stored), bytes));
        return bytes;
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
        byte[]? compactAnchor = null;
        var records = new List<ResourceGovernanceRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            version = reader.GetInt64(0);
            if (reader.IsDBNull(1)) continue;
            var sequence = reader.GetInt64(1);
            var format = reader.GetString(2);
            var record = Decode(sequence, format, reader.GetFieldValue<byte[]>(3), reader.GetString(4),
                format == Compact.Format ? compactAnchor : anchor);
            if (PostgreSqlGovernancePayload.Anchor(sequence) == sequence)
                anchor = format == ResourceGovernanceRecord.V1Format ? record.Payload.ToArray() : null;
            if (Compact.Anchor(sequence) == sequence)
                compactAnchor = format == Compact.Format ? record.Payload.ToArray() : null;
            records.Add(record);
        }

        return ResourceGovernanceStream.Create(version, records);
    }

    private static ResourceGovernanceRecord Decode(long sequence, string format, byte[] stored, string checksum, byte[]? anchor) =>
        format == Compact.Format
            ? ResourceGovernanceRecord.FromPersisted(sequence, ResourceGovernanceRecord.V1Format,
                Compact.Decode(sequence, stored, anchor), checksum)
            : PostgreSqlGovernancePayload.Decode(sequence, format, stored, checksum, anchor);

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

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        cancellationToken = budget.Token;
        await using (var bounds = new NpgsqlCommand("set local lock_timeout='5s'", connection, transaction))
            await bounds.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        var authority = new RelationalInstanceAuthority(
            async token => await dataSource.OpenConnectionAsync(token).ConfigureAwait(false), "", true, new(), incarnation);
        var fence = new GovernanceFence(partitionId.Value, checkpoints?.Keys ?? [], workflowHead?.Instance);
        await authority.VerifyStoreAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await fence.LockAsync(authority, connection, transaction, cancellationToken).ConfigureAwait(false);
        var workflowCurrent = true;
        if (checkpoints is not null)
        {
            foreach (var (instance, version) in checkpoints.OrderBy(pair => pair.Key.Value))
            {
                await using var check = new NpgsqlCommand(
                    "select stream_version from orcacore_checkpoints where instance_id = @id for share", connection, transaction);
                check.Parameters.AddWithValue("id", instance.Value);
                if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long current || current != version)
                    workflowCurrent = false;
            }
        }

        if ((workflowHead ?? fence.ExpectedHead) is { } head)
        {
            // Workflow appends update this row in the same transaction as their journal facts.
            await using var check = new NpgsqlCommand(
                "select stream_version from orcacore_stream_heads where instance_id = @id for share", connection, transaction);
            check.Parameters.AddWithValue("id", head.Instance.Value);
            if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long current || current != head.Version)
                workflowCurrent = false;
        }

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
        bool compact;
        var cached = Volatile.Read(ref lastAnchor);
        var anchorSequence = PostgreSqlGovernancePayload.Anchor(copied[0].Sequence);
        await using (var lockHead = new NpgsqlCommand(
                         """
                         select s.version, a.format_id,
                                case when a.format_id = @compact and sha256(a.payload) = @digest then null else a.payload end
                         from orcacore_resource_governance_streams s
                         left join lateral (
                             select format_id, payload from orcacore_resource_governance_records
                             where partition_id = s.partition_id
                               and ((sequence = @compact_anchor and format_id = @compact)
                                 or (sequence = @anchor and format_id = @full))
                             order by sequence limit 1
                         ) a on true
                         where s.partition_id = @partition_id
                         for update of s
                         """,
                         connection,
                         transaction))
        {
            lockHead.Parameters.AddWithValue(
                "partition_id",
                NpgsqlDbType.Text,
                partitionId.Value);
            AddAnchorParameters(lockHead, cached);
            lockHead.Parameters.AddWithValue("compact_anchor", Compact.Anchor(copied[0].Sequence));
            lockHead.Parameters.AddWithValue("anchor", anchorSequence);
            lockHead.Parameters.AddWithValue("full", ResourceGovernanceRecord.V1Format);
            await using var reader = await lockHead.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("Missing governance stream head.");
            actualVersion = reader.GetInt64(0);
            compact = !reader.IsDBNull(1) && reader.GetString(1) == Compact.Format;
            anchor = actualVersion == expectedVersion ? ReadAnchor(reader, 1, cached) : null;
        }

        if (actualVersion != expectedVersion)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ResourceGovernanceAppendResult.Conflict(actualVersion);
        }

        if (!workflowCurrent ||
            !await fence.ValidateAsync(authority, connection, transaction, cancellationToken).ConfigureAwait(false))
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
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
            if (Compact.Anchor(record.Sequence) == record.Sequence)
            {
                anchor = payload.ToArray();
                packed = Compact.CompressAnchor(payload.Span);
                compact = packed is not null;
            }
            else if (compact && anchor is not null)
                packed = Compact.Pack(anchor, payload.Span);
            else if (PostgreSqlGovernancePayload.Anchor(record.Sequence) == record.Sequence)
                anchor = payload.ToArray();
            else if (anchor is not null)
                packed = PostgreSqlGovernancePayload.Pack(anchor, payload.Span);
            insert.Parameters.AddWithValue("format_id", NpgsqlDbType.Text,
                packed is null ? record.FormatId : compact ? Compact.Format : PostgreSqlGovernancePayload.Shared);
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
            await Internal.RelationalMigrationRunner.ApplyAsync(connection,
                PostgreSqlWorkflowStoreMigrations.Journal, PostgreSqlWorkflowStoreMigrations.All,
                cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await Internal.RelationalMigrationRunner.LockSchemaAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await using (var identity = new NpgsqlCommand(
                "select incarnation from orcacore_execution_store where protocol = 2 for share", connection, transaction))
                incarnation.Verify(await identity.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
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
                connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref initialized, 1);
        }
        finally
        {
            initializeGate.Release();
        }
    }
}
