using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

// New selectors deliberately do not extend any historical certification class.
public static class ProviderNativeFaultCertification
{
    public sealed record Transition(Func<Task> Write, Func<Task> Verify, ProviderCommitBatch? Batch,
        ProviderCommitBatch Canary, global::OrcaCore.Abstractions.Providers.Dag.DagRunSubscriptionV1? Subscription = null);
    public static DateTimeOffset Now { get; } = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    public static ProviderCommitBatch WorkflowBatch()
    {
        var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var definition = DefinitionId.New();
        var wait = WaitId.Parse(Guid.CreateVersion7().ToString());
        var timer = TimerId.New();
        var command = CommandId.New();
        var correlation = CorrelationId.Create("native-fault");
        const string name = "native-fault-event";
        var inbound = new DurableEventEnvelope
        {
            EventId = EventId.Create(Guid.CreateVersion7().ToString()), EventName = name, CorrelationId = correlation, OccurredAt = Now,
            PayloadContentType = "application/json", Payload = "{\"amount\":7}"u8.ToArray(),
            Route = new() { Kind = InboxRouteKinds.Direct, InstanceId = id }
        };
        return new()
        {
            StreamId = new(id), ExpectedVersion = StreamVersion.Empty,
            Events =
            [
                new WorkflowStartedEvent { EventId = EventId.Create(Guid.CreateVersion7().ToString()), InstanceId = id, CommandId = command,
                    CausationId = CausationId.New(), OccurredAt = Now, RootInstanceId = id,
                    DefinitionId = definition, DefinitionVersion = DefinitionVersion.Initial },
                new WorkflowWaitRegisteredEvent { EventId = EventId.Create(Guid.CreateVersion7().ToString()), InstanceId = id, CommandId = command,
                    CausationId = CausationId.New(), OccurredAt = Now, WaitId = wait, EventName = name,
                    CorrelationId = correlation, Mode = WaitMode.Cold, TimeoutTimerId = timer },
                new WorkflowTimerScheduledEvent { EventId = EventId.Create(Guid.CreateVersion7().ToString()), InstanceId = id, CommandId = command,
                    CausationId = CausationId.New(), OccurredAt = Now, TimerId = timer,
                    FireAt = Now.AddHours(1), WakeupName = "timeout" }
            ],
            Checkpoint = new(id, new(3), "application/json", "{\"balance\":11}"u8.ToArray())
            {
                DefinitionId = definition, DefinitionVersion = DefinitionVersion.Initial, Status = WorkflowInstanceStatus.Waiting,
                RuntimeState = new() { CreatedAt = Now, UpdatedAt = Now,
                    ActiveWaits = [new(wait, name, correlation, Now, WaitMode.Cold, null, timer)],
                    ActiveTimers = [new(timer, Now.AddHours(1), "timeout", Now)] }
            },
            InboxOperations = [new(inbound.EventId, InboxRecordState.Received)
                { EnvelopeFingerprint = "native-fault-envelope", Envelope = inbound }],
            InboxRouteMutations = [new(InboxRouteKey.Direct(id, EventName.Create(name), EventContractVersion.Initial, correlation), 0)],
            OutboxRecords = [new(OutboxRecordId.New(), "native-fault-status", "{\"status\":7}"u8.ToArray())],
            StartIdempotencyOperations = [new("native-" + id, id, definition, DefinitionVersion.Initial, "plan-7", "input-11")],
            ProjectionOperations = [new(id, ProjectionOperationKind.UpsertSummary) { InstanceSnapshot = new()
            {
                InstanceId = id, RootInstanceId = id, DefinitionId = definition, DefinitionVersion = DefinitionVersion.Initial,
                Status = WorkflowInstanceStatus.Waiting, StreamVersion = 3, CreatedAt = Now, UpdatedAt = Now,
                ActiveWaits = [new() { WaitId = wait, EventName = name, EventContractVersion = 1, CorrelationId = correlation,
                    RegisteredAt = Now, Status = "Active", Mode = "Cold" }]
            }}],
            TimerSchedules = [new() { TimerId = timer, InstanceId = id, CommandId = command,
                FireAt = Now.AddHours(1), WakeupName = "timeout" }]
        };
    }

    public static async Task<Transition> PrepareAsync(string domain, IWorkflowEventStore store,
        ICheckpointGuardedResourceGovernanceStore governance, Func<IWorkflowEventStore> cold,
        Func<ICheckpointGuardedResourceGovernanceStore> coldGovernance, CancellationToken token)
    {
        // Unrelated canary includes every workflow component too.
        var canary = WorkflowBatch();
        Assert.True((await store.AppendAsync(canary, token)).IsSuccess);
        if (domain == "governance")
        {
            var partition = ResourceGovernancePartitionId.Create("native-target");
            var other = ResourceGovernancePartitionId.Create("native-canary");
            Assert.Equal(new ResourceGovernanceAppendResult.Committed(1), await governance.AppendAsync(other, 0, [Record(1, "unchanged")], token));
            Assert.Equal(new ResourceGovernanceAppendResult.Committed(1), await governance.AppendAsync(partition, 0, [Record(1, "baseline")], token));
            var records = new[] { Record(2, "two"), Record(3, "three") };
            async Task Write() => Assert.Equal(new ResourceGovernanceAppendResult.Committed(3),
                await governance.AppendIfCurrentAsync(partition, 1, records,
                    new Dictionary<InstanceId, long> { [canary.StreamId.InstanceId] = 3 }, token));
            async Task Verify()
            {
                var actual = await coldGovernance().LoadAsync(partition, token);
                Assert.Equal(3, actual.Version);
                var expected = new[] { Record(1, "baseline"), Record(2, "two"), Record(3, "three") };
                Assert.Equal(expected.Length, actual.Records.Count);
                for (var i = 0; i < expected.Length; i++) AssertRecord(expected[i], actual.Records[i]);
                var head = await coldGovernance().LoadLatestAsync(partition, token);
                Assert.Equal(3, head.Version);
                AssertRecord(Record(3, "three"), head.Record!);
                var canaryGovernance = await coldGovernance().LoadAsync(other, token);
                Assert.Equal(1, canaryGovernance.Version);
                AssertRecord(Record(1, "unchanged"), Assert.Single(canaryGovernance.Records));
                await VerifyWorkflowAsync(cold(), canary, token);
            }
            return new(Write, Verify, null, canary);
        }
        var dag = domain == "dag" ? await DagRunCertification.PrepareNativeFaultAsync(store, token) : default;
        var batch = dag.Batch ?? WorkflowBatch();
        async Task Append() { var result = await store.AppendAsync(batch, token); Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : ""); }
        async Task VerifyAppend()
        {
            var reader = cold();
            if (domain == "dag")
            {
                var checkpoint = (await reader.LoadDagRunCheckpointAsync(batch.StreamId, token)).Value;
                Assert.Equal(2, checkpoint.StreamVersion.Value);
                Assert.Equal(batch.DagRun!.Checkpoint.Payload, checkpoint.Payload);
                (await reader.LoadDagRunTailAsync(batch.StreamId, new(1), token)).Should().BeEquivalentTo(batch.DagRun.Records, o => o.WithStrictOrdering());
            }
            else
            {
                await VerifyWorkflowAsync(reader, batch, token);
            }
            await VerifyWorkflowAsync(reader, canary, token);
        }
        return new(Append, VerifyAppend, batch, canary, dag.Subscription);
    }

    private static async Task VerifyWorkflowAsync(IWorkflowEventStore reader, ProviderCommitBatch batch, CancellationToken token)
    {
        (await reader.LoadTailAsync(batch.StreamId, StreamVersion.Empty, token)).Should().BeEquivalentTo(batch.Events, o => o.WithStrictOrdering());
        (await reader.LoadCheckpointAsync(batch.StreamId.InstanceId, token)).Value.Should().BeEquivalentTo(batch.Checkpoint);
        var expectedBinding = batch.StartIdempotencyOperations.Single();
        var binding = (await ((IWorkflowStartIdempotencyStore)reader).GetStartedAsync(expectedBinding.IdempotencyKey, token)).Value;
        binding.Should().BeEquivalentTo(expectedBinding);
        var inbox = (await ((IWorkflowInboxStore)reader).GetAsync(batch.StreamId.InstanceId, batch.InboxOperations.Single().EventId, token)).Value;
        Assert.Equal(InboxRecordState.Received, inbox.State);
        Assert.Equal(batch.InboxOperations.Single().EnvelopeFingerprint, inbox.EnvelopeFingerprint);
        inbox.Envelope.Should().BeEquivalentTo(batch.InboxOperations.Single().Envelope);
        (await ((IWorkflowProjectionStore)reader).GetAsync(batch.StreamId.InstanceId, token)).Value.Should()
            .BeEquivalentTo(batch.ProjectionOperations.Single().InstanceSnapshot);
        Assert.Equal(OutboxRecordState.Pending, (await ((IWorkflowOutboxStore)reader).GetStateAsync(batch.OutboxRecords.Single().OutboxRecordId, token)).Value);
    }

    private static ResourceGovernanceRecord Record(long sequence, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return ResourceGovernanceRecord.FromPersisted(sequence, ResourceGovernanceRecord.V1Format, bytes,
            Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static void AssertRecord(ResourceGovernanceRecord expected, ResourceGovernanceRecord actual)
    {
        Assert.Equal(expected.Sequence, actual.Sequence);
        Assert.Equal(expected.FormatId, actual.FormatId);
        Assert.True(string.Equals(expected.Checksum, actual.Checksum, StringComparison.Ordinal), "Governance checksum differs.");
        Assert.True(expected.Payload.Span.SequenceEqual(actual.Payload.Span), "Governance payload bytes differ.");
    }

    public static async Task<SortedDictionary<string, string[]>> FrameAsync(DbConnection connection, string schema, bool sqlServer, CancellationToken token)
    {
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(token);
        var tables = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = sqlServer
                ? "select TABLE_NAME from INFORMATION_SCHEMA.TABLES where TABLE_SCHEMA=@schema and TABLE_TYPE='BASE TABLE'"
                : "select tablename from pg_tables where schemaname=@schema";
            var parameter = command.CreateParameter(); parameter.ParameterName = "schema"; parameter.Value = schema; command.Parameters.Add(parameter);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) tables.Add(reader.GetString(0));
        }
        var frame = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var table in tables.Order(StringComparer.Ordinal))
        {
            if (!table.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') || !schema.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                throw new InvalidDataException("Unexpected fixture identifier.");
            await using var command = connection.CreateCommand();
            command.CommandText = sqlServer ? $"select * from [{schema}].[{table}]" : $"select * from \"{schema}\".\"{table}\"";
            await using var reader = await command.ExecuteReaderAsync(token);
            var rows = new List<string>();
            while (await reader.ReadAsync(token))
            {
                var row = new SortedDictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < reader.FieldCount; i++) row.Add(reader.GetName(i), reader.IsDBNull(i) ? null : reader.GetValue(i));
                rows.Add(JsonSerializer.Serialize(row));
            }
            frame[table] = rows.Order(StringComparer.Ordinal).ToArray();
        }
        if (sqlServer && frame.TryGetValue("orcacore_provider_state", out var documents))
        {
            foreach (var row in documents)
            {
                using var record = JsonDocument.Parse(row);
                var key = record.RootElement.GetProperty("state_key").GetString();
                using var payload = JsonDocument.Parse(record.RootElement.GetProperty("payload_json").GetString()!);
                foreach (var component in payload.RootElement.EnumerateObject())
                    frame[$"doc:{key}:{component.Name}"] = component.Value.ValueKind == JsonValueKind.Array
                        ? component.Value.EnumerateArray().Select(Canonical).Order(StringComparer.Ordinal).ToArray()
                        : [Canonical(component.Value)];
            }
        }
        return frame;
    }

    private static string Canonical(JsonElement value)
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes)) Write(value, writer);
        return Encoding.UTF8.GetString(bytes.ToArray());
        static void Write(JsonElement element, Utf8JsonWriter writer)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    { writer.WritePropertyName(property.Name); Write(property.Value, writer); }
                    writer.WriteEndObject(); break;
                case JsonValueKind.Array:
                    writer.WriteStartArray(); foreach (var item in element.EnumerateArray()) Write(item, writer); writer.WriteEndArray(); break;
                case JsonValueKind.String: writer.WriteStringValue(element.GetString()); break;
                default: element.WriteTo(writer); break;
            }
        }
    }

    public static void EqualFrame(SortedDictionary<string, string[]> expected, SortedDictionary<string, string[]> actual)
    {
        Assert.Equal(expected.Keys, actual.Keys);
        foreach (var table in expected.Keys) Assert.True(expected[table].SequenceEqual(actual[table], StringComparer.Ordinal), "Committed component changed: " + table);
    }

    public static string Digest(SortedDictionary<string, string[]> frame) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(frame)));
}
