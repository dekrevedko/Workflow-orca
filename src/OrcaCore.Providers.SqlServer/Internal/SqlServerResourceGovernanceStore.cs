using OrcaCore.Abstractions.Providers;
using System.Text.Json;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed class SqlServerResourceGovernanceStore(SqlServerStateDocumentStore documents,
    WorkflowCatalogIncarnation? shared = null)
    : ICheckpointGuardedResourceGovernanceStore
{
    private readonly WorkflowCatalogIncarnation incarnation = shared ?? new();
    // Every partition shares one locked document. Queue this host's writers before
    // opening SQL transactions so they don't spend their lock budget behind each other.
    // Cross-host serialization and ownership checks still happen in the transaction.
    private readonly SemaphoreSlim appendGate = new(1, 1);
    private int initialized;

    private async ValueTask PinReadAsync(CancellationToken token)
    {
        if (Volatile.Read(ref initialized) != 0) return;
        await documents.InitializeAsync(token).ConfigureAwait(false);
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(documents.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"select incarnation from {SqlServerSchema.QuoteSchema(documents.Schema)}.orcacore_execution_store where protocol = 2";
        incarnation.Verify(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
        Volatile.Write(ref initialized, 1);
    }

    public async ValueTask<ResourceGovernanceHead> LoadLatestAsync(
        ResourceGovernancePartitionId partitionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(partitionId);
        await PinReadAsync(cancellationToken).ConfigureAwait(false);
        var payload = await documents.ReadPayloadAsync(SqlServerStateDocumentStore.ResourceGovernanceStateKey, cancellationToken)
            .ConfigureAwait(false);
        if (payload is null) return ResourceGovernanceHead.Create(partitionId, 0, null);

        // The experimental adapter stores all partitions in a single JSON document.
        // Parse the container but materialize only the requested partition's last record.
        using var document = JsonDocument.Parse(payload);
        var head = ResourceGovernanceHead.Create(partitionId, 0, null);
        var found = false;
        foreach (var stream in document.RootElement.GetProperty("streams").EnumerateArray())
        {
            if (!string.Equals(stream.GetProperty("partitionId").GetString(), partitionId.Value, StringComparison.Ordinal))
                continue;
            if (found) throw new InvalidDataException($"Duplicate governance partition '{partitionId}'.");
            found = true;
            var records = stream.GetProperty("records");
            var count = records.GetArrayLength();
            // Documents written before the explicit version field used the atomic list length as the head.
            var version = stream.TryGetProperty("version", out var storedVersion) ? storedVersion.GetInt64() : count;
            if (version != count)
                throw new InvalidDataException($"Governance partition '{partitionId}' declares version {version} with {count} records.");
            var record = count == 0 ? null : records[count - 1].Deserialize<ResourceGovernanceRecord>(SqlServerStateDocumentStore.JsonOptions);
            head = ResourceGovernanceHead.Create(partitionId, version, record);
        }

        return head;
    }

    public async ValueTask<ResourceGovernanceStream> LoadAsync(
        ResourceGovernancePartitionId partitionId,
        CancellationToken cancellationToken = default)
    {
        await PinReadAsync(cancellationToken).ConfigureAwait(false);
        return await documents.ReadAsync(
            SqlServerStateDocumentStore.ResourceGovernanceStateKey, Restore,
            engine => engine.LoadAsync(partitionId, cancellationToken).AsTask(),
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<ResourceGovernanceAppendResult> AppendAsync(
        ResourceGovernancePartitionId partitionId,
        long expectedVersion,
        IReadOnlyList<ResourceGovernanceRecord> records,
        CancellationToken cancellationToken = default) =>
        await AppendGuardedAsync(partitionId, expectedVersion, records, null, cancellationToken, null, null)
            .ConfigureAwait(false);

    public async ValueTask<ResourceGovernanceAppendResult> AppendIfCurrentAsync(
        ResourceGovernancePartitionId partitionId, long expectedVersion, IReadOnlyList<ResourceGovernanceRecord> records,
        IReadOnlyDictionary<InstanceId, long> checkpoints, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checkpoints);
        if (checkpoints.Count == 0)
            return await AppendAsync(partitionId, expectedVersion, records, cancellationToken).ConfigureAwait(false);
        return await AppendGuardedAsync(partitionId, expectedVersion, records,
            checkpoints, cancellationToken, null, null).ConfigureAwait(false);
    }

    public ValueTask<ResourceGovernanceAppendResult> AppendIfWorkflowHeadCurrentAsync(
        ResourceGovernancePartitionId partitionId, long expectedVersion, IReadOnlyList<ResourceGovernanceRecord> records,
        InstanceId instanceId, long workflowVersion, CancellationToken cancellationToken = default) =>
        AppendGuardedAsync(partitionId, expectedVersion, records, null, cancellationToken, instanceId, workflowVersion);

    private async ValueTask<ResourceGovernanceAppendResult> AppendGuardedAsync(
        ResourceGovernancePartitionId partitionId, long expectedVersion, IReadOnlyList<ResourceGovernanceRecord> records,
        IReadOnlyDictionary<InstanceId, long>? checkpoints, CancellationToken cancellationToken,
        InstanceId? confirmation, long? expectedHead)
    {
        var current = true;
        var authority = new RelationalInstanceAuthority(_ => throw new NotSupportedException(),
            SqlServerSchema.QuoteSchema(documents.Schema) + ".", false, new(), incarnation);
        var fence = new GovernanceFence(partitionId.Value, checkpoints?.Keys ?? [], confirmation);
        await appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await documents.ExecuteAsync<SqlServerResourceGovernanceStateEngine, ResourceGovernanceAppendResult>(
                SqlServerStateDocumentStore.ResourceGovernanceStateKey, Restore,
                async engine => current
                    ? await engine.AppendAsync(partitionId, expectedVersion, records, cancellationToken).ConfigureAwait(false)
                    : new ResourceGovernanceAppendResult.Conflict((await engine.LoadAsync(partitionId, cancellationToken).ConfigureAwait(false)).Version),
                Capture, cancellationToken,
                validate: async (connection, transaction) =>
                {
                    if (current)
                        current = await fence.ValidateAsync(authority, connection, transaction, cancellationToken, deferSignals: true).ConfigureAwait(false);
                },
                beforeLock: async (connection, transaction) =>
                {
                    await authority.VerifyStoreAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                    await fence.LockAsync(authority, connection, transaction, cancellationToken).ConfigureAwait(false);
                    var prefix = SqlServerSchema.QuoteSchema(documents.Schema) + ".";
                    var rows = new SqlServerWorkflowRecords(connection, transaction, prefix);
                    if (checkpoints is not null)
                    {
                        await rows.KeysAsync(checkpoints.Keys.Select(id => ("checkpoint", id.Value.ToString("D"))),
                            cancellationToken).ConfigureAwait(false);
                        var actual = rows.Snapshot().Checkpoints.ToDictionary(c => c.InstanceId, c => c.StreamVersion.Value);
                        current = checkpoints.All(pair => actual.TryGetValue(pair.Key, out var value) && value == pair.Value);
                    }
                    async Task<bool> MatchesHeadAsync(InstanceId instance, long? expected)
                    {
                        await using var command = rows.Command(
                            $"""
                            select stream_version from {prefix}orcacore_stream_heads where instance_id=@id
                                and stream_version=coalesce((select top (1) stream_version from {prefix}orcacore_stream_events
                                    where instance_id=@id order by stream_version desc),0)
                            """);
                        command.Parameters.AddWithValue("@id", instance.Value);
                        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long version &&
                            version == expected;
                    }
                    if (confirmation is not null)
                        current = current && await MatchesHeadAsync(confirmation, expectedHead).ConfigureAwait(false);
                    if (fence.ExpectedHead is { } head)
                        current = current && (confirmation is null || confirmation.Equals(head.Instance)) &&
                            await MatchesHeadAsync(head.Instance, head.Version).ConfigureAwait(false);
                },
                beforeCommit: (connection, transaction, result) => result is ResourceGovernanceAppendResult.Committed
                    ? fence.SignalCommittedAsync(authority, connection, transaction, cancellationToken)
                    : Task.CompletedTask,
                // A lost compare-and-swap must commit any observed authority changes,
                // but rewriting the entire unchanged history delays all other writers.
                shouldSave: static result => result is ResourceGovernanceAppendResult.Committed).ConfigureAwait(false);
        }
        finally
        {
            appendGate.Release();
        }
    }

    private static SqlServerResourceGovernanceStateEngine Restore(string? payload) =>
        payload is null
            ? new SqlServerResourceGovernanceStateEngine()
            : new SqlServerResourceGovernanceStateEngine(
                JsonSerializer.Deserialize<SqlServerResourceGovernanceStateEngine.StateSnapshot>(
                    payload,
                    SqlServerStateDocumentStore.JsonOptions)
                ?? throw new InvalidOperationException("The SQL Server resource-governance state document was empty."));

    private static string Capture(SqlServerResourceGovernanceStateEngine engine) =>
        JsonSerializer.Serialize(engine.Capture(), SqlServerStateDocumentStore.JsonOptions);
}
