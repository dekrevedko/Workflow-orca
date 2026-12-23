using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.Providers.SqlServer.Internal.Conversion;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerConversionWorkflowTests(SqlServerContainerFixture database)
{
    internal static async Task<string> SeedAsync(CancellationToken token)
    {
        var engine = new SqlServerWorkflowStateEngine { ClaimTime = ProviderNativeFaultCertification.Now };
        Assert.True((await engine.AppendAsync(ProviderNativeFaultCertification.WorkflowBatch(), token)).IsSuccess);
        return WorkflowRecord.Json(engine.Capture());
    }

    [Fact]
    public async Task ExactWorkflowKeepsOriginalBytesAndIndependentSequenceCeilings()
    {
        var raw = await SeedAsync(TestContext.Current.CancellationToken);
        var original = LegacyWorkflow.Decode(raw, 5000);
        Assert.Equal(raw, WorkflowRecord.Json(original));
        Assert.Single(original.Checkpoints);
        Assert.Equal(3, Assert.Single(original.Streams).Events.Count);
        Assert.Throws<InvalidDataException>(() => LegacyWorkflow.Decode(raw, 0));
        Assert.Throws<InvalidDataException>(() => LegacyWorkflow.Decode(raw.Replace(
            "\"recovery\":", "\"recovery\":{},\"recovery\":", StringComparison.Ordinal), 5000));
        Assert.Throws<InvalidDataException>(() => LegacyWorkflow.Decode(raw.Replace(
            "\"workerTurn\":", "\"workerTurn\":77,\"workerTurn\":", StringComparison.Ordinal), 5000));
    }

    [Fact]
    public async Task ContinueAsNewRetainsTheInstanceDeadlineAndRetiresTheGenerationTimeout()
    {
        var state = SqlServerWorkflowStore.ReadSnapshot(await SeedAsync(TestContext.Current.CancellationToken));
        var stream = Assert.Single(state.Streams);
        var checkpoint = Assert.Single(state.Checkpoints);
        var deadline = (WorkflowTimerScheduledEvent)stream.Events[2].Restore() with
        {
            TimerId = TimerId.New(), WakeupName = "workflow-deadline", EventId = EventId.Create(Guid.NewGuid().ToString())
        };
        var rollover = new WorkflowContinuedAsNewEvent
        {
            EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = stream.InstanceId, Generation = 1,
            OccurredAt = deadline.OccurredAt, CommandId = CommandId.New(), CausationId = CausationId.New(),
            PreviousStreamVersion = new(4)
        };
        var migrated = state with
        {
            Streams = [stream with { Events = [.. stream.Events,
                SqlServerWorkflowStateEngine.PersistedWorkflowEvent.Capture(deadline),
                SqlServerWorkflowStateEngine.PersistedWorkflowEvent.Capture(rollover)] }],
            Checkpoints = [checkpoint with
            {
                StreamVersion = new(5), ContinueAsNewGeneration = 1, Status = WorkflowInstanceStatus.Running,
                RuntimeState = checkpoint.RuntimeState with
                {
                    ActiveWaits = [],
                    ActiveTimers = [new(deadline.TimerId, deadline.FireAt, deadline.WakeupName, deadline.OccurredAt)]
                }
            }]
        };
        var source = JsonNode.Parse(WorkflowRecord.Json(migrated))!;
        var request = source["timers"]![0]!["request"]!;
        request["timerId"] = deadline.TimerId.Value;
        request["wakeupName"] = deadline.WakeupName;
        var restored = LegacyWorkflow.Decode(source.ToJsonString(), 10);
        Assert.Equal(1, Assert.Single(restored.Checkpoints).ContinueAsNewGeneration);
        source["timers"]!.AsArray().Clear();
        Assert.Throws<InvalidDataException>(() => LegacyWorkflow.Decode(source.ToJsonString(), 10));
    }

    [Fact]
    public async Task SettledTimerInTailDoesNotRequireDeliveryFromOlderCheckpoint()
    {
        var state = SqlServerWorkflowStore.ReadSnapshot(await SeedAsync(TestContext.Current.CancellationToken));
        var stream = Assert.Single(state.Streams);
        var timer = (WorkflowTimerScheduledEvent)stream.Events[2].Restore();
        var fired = new WorkflowTimerFiredEvent
        {
            EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = stream.InstanceId, TimerId = timer.TimerId,
            OccurredAt = timer.FireAt, CommandId = CommandId.New(), CausationId = CausationId.New()
        };
        var source = JsonNode.Parse(WorkflowRecord.Json(state with
        {
            Streams = [stream with { Events = [.. stream.Events, SqlServerWorkflowStateEngine.PersistedWorkflowEvent.Capture(fired)] }]
        }))!;
        source["timers"]!.AsArray().Clear();
        var restored = LegacyWorkflow.Decode(source.ToJsonString(), 10);
        Assert.Equal(4, Assert.Single(restored.Streams).Events.Count);
        Assert.Equal(3, Assert.Single(restored.Checkpoints).StreamVersion.Value);
    }

    [Theory]
    [InlineData("missing-subscriptions")]
    [InlineData("missing-ledger")]
    [InlineData("missing-receipts")]
    [InlineData("unknown-field")]
    [InlineData("missing-field")]
    [InlineData("duplicate-instance")]
    [InlineData("duplicate-start")]
    [InlineData("duplicate-work")]
    [InlineData("duplicate-event")]
    [InlineData("broken-stream")]
    [InlineData("bad-version")]
    [InlineData("altered-projection")]
    [InlineData("bad-type")]
    [InlineData("bad-identity")]
    [InlineData("counter")]
    [InlineData("duplicate-timer")]
    [InlineData("duplicate-delivery")]
    [InlineData("missing-timer")]
    [InlineData("wrong-timer-id")]
    [InlineData("wrong-timer")]
    [InlineData("wrong-wait-mode")]
    [InlineData("wrong-inbox-target")]
    [InlineData("wrong-start-definition")]
    public async Task DamagedSourceIsRejectedBeforeCopy(string cut)
    {
        var root = JsonNode.Parse(await SeedAsync(TestContext.Current.CancellationToken))!.AsObject();
        var stream = root["streams"]![0]!;
        var events = stream["events"]!.AsArray();
        switch (cut)
        {
            case "missing-subscriptions": Assert.True(root.Remove("subscriptions")); break;
            case "missing-ledger": Assert.True(root.Remove("recovery")); break;
            case "missing-receipts": Assert.True(root["recovery"]!.AsObject().Remove("receipts")); break;
            case "unknown-field": root["timers"]![0]!["unknown"] = 1; break;
            case "missing-field": Assert.True(root["outbox"]![0]!.AsObject().Remove("claimedUntil")); break;
            case "duplicate-instance": root["streams"]!.AsArray().Add(stream.DeepClone()); break;
            case "duplicate-start": root["startIdempotency"]!.AsArray().Add(root["startIdempotency"]![0]!.DeepClone()); break;
            case "duplicate-work": root["outbox"]!.AsArray().Add(root["outbox"]![0]!.DeepClone()); break;
            case "duplicate-event": events[2] = events[1]!.DeepClone(); break;
            case "broken-stream": events.RemoveAt(2); break;
            case "bad-version": root["checkpoints"]![0]!["streamVersion"] = 9; break;
            case "altered-projection": root["summaries"]![0]!["streamVersion"] = 2; break;
            case "bad-type": events[0]!["eventType"] = "unreadable-v2"; break;
            case "bad-identity": stream["instanceId"] = Guid.NewGuid(); break;
            case "duplicate-timer": root["timers"]!.AsArray().Add(root["timers"]![0]!.DeepClone()); break;
            case "duplicate-delivery": root["inbox"]!.AsArray().Add(root["inbox"]![0]!.DeepClone()); break;
            case "missing-timer": root["timers"]!.AsArray().Clear(); break;
            case "wrong-timer-id": root["timers"]![0]!["request"]!["timerId"] = Guid.NewGuid(); break;
            case "wrong-timer": root["timers"]![0]!["request"]!["wakeupName"] = "altered"; break;
            case "wrong-wait-mode":
                var wait = root["checkpoints"]![0]!["runtimeState"]!["activeWaits"]![0]!;
                wait["mode"] = wait["mode"]!.GetValue<int>() == 0 ? 1 : 0;
                break;
            case "wrong-inbox-target": root["inbox"]![0]!["envelope"]!["route"]!["instanceId"] = Guid.NewGuid(); break;
            case "wrong-start-definition": root["startIdempotency"]![0]!["definitionId"] = Guid.NewGuid(); break;
            case "counter": root["nextInboxAcceptanceSequence"] = 0; break;
        }
        Assert.Throws<InvalidDataException>(() => LegacyWorkflow.Decode(root.ToJsonString(), 5000));
    }

    [Theory]
    [InlineData("delete from {0}orcacore_stream_events where stream_version=3")]
    [InlineData("update {0}orcacore_workflow_records set payload_json=json_modify(payload_json,'$.payload','AQID') where family='checkpoint'")]
    [InlineData("update {0}orcacore_workflow_records set generation=10 where family='inbox'")]
    [InlineData("update {0}orcacore_acceptance set high_water=high_water+1")]
    [InlineData("delete from {0}orcacore_workflow_records where family='projection'")]
    [InlineData("insert {0}orcacore_subscription_members(instance_id,ordinal,event_name,version,lookup_digest) values(newid(),1,N'extra',1,0x00)")]
    [Trait("AC", "AC-695")]
    public async Task IndependentReadbackDetectsEvenConsistentLookingDamage(string mutation)
    {
        var token = TestContext.Current.CancellationToken;
        var original = LegacyWorkflow.Decode(await SeedAsync(token), 10);
        var documents = await database.CreateDocumentsAsync();
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        var target = new OfflineStore(connection, transaction, SqlServerSchema.QuoteSchema(documents.Schema) + ".");
        var writer = new SqlServerWorkflowRecords(connection, transaction, target.Prefix);
        await writer.ImportAsync(original, token);
        var witness = await LegacyWorkflow.ReconcileAsync(original, target, token);
        Assert.Equal(32, witness.Length);
        Assert.Equal(witness, await LegacyWorkflow.ReconcileAsync(original, target, token));
        await using var command = target.Command(mutation.Replace("{0}", target.Prefix, StringComparison.Ordinal));
        Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
        await Assert.ThrowsAsync<InvalidDataException>(() => LegacyWorkflow.ReconcileAsync(original, target, token));
        await transaction.RollbackAsync(token);
    }
}
