using System.Text.Json;
using AwesomeAssertions;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    // restart must kill the dedicated database process and reopen the same data in a fresh provider.
    public static async Task DatabaseCrashRecoveryAsync(IWorkflowEventStore before,
        Func<CancellationToken, Task<IWorkflowEventStore>> restart, CancellationToken token)
    {
        var run = Initial();
        var graphNodes = run.Graph.Nodes.ToArray();
        graphNodes[0] = graphNodes[0] with { OutputContractKey = "input" };
        run = run with { Graph = run.Graph with { Nodes = graphNodes } };
        var creation = Creation(run);
        (await before.AppendAsync(creation, token)).IsSuccess.Should().BeTrue();
        var firstFence = (await before.AcquireDagRunLeaseAsync(Request(run.RunId), token)).Fence!;
        var first = Admit(run, firstFence);
        (await before.AppendAsync(first, token)).IsSuccess.Should().BeTrue();
        await before.ReleaseDagRunLeaseAsync(firstFence, token);
        run = Snapshot(first);
        var joinFence = (await before.AcquireDagRunLeaseAsync(Request(run.RunId) with
            { Purpose = DagRunLeasePurposeV1.ChildJoin }, token)).Fence!;
        var joinedAt = run.UpdatedAt.AddTicks(1);
        var joined = run.Nodes[0] with { State = DagNodeStateV1.Succeeded, Output = Value(), CompletedAt = joinedAt };
        var nodes = run.Nodes.ToArray(); nodes[0] = joined;
        var joinedRecord = new DagRunRecordV1(1, DagRunRecordKindV1.ChildJoined, run.RunId, Guid.NewGuid(),
            run.StreamVersion.Next(), run.State, null,
            [new(0, joined.State, joined.ChildInstanceId, null, joined.Output, null, joined.ReadyAt, joined.StartedAt, joinedAt)], joinedAt, null);
        run = run with { StreamVersion = joinedRecord.StreamVersion, Nodes = nodes, UpdatedAt = joinedAt };
        var join = Batch(run, [joinedRecord], joinFence, []);
        (await before.AppendAsync(join, token)).IsSuccess.Should().BeTrue();
        var stream = WorkflowStreamId.ForDagRun(run.RunId);
        var checkpoint = (await before.LoadDagRunCheckpointAsync(stream, token)).Value;
        var records = await before.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);

        var after = await restart(token);
        var restored = (await after.LoadDagRunCheckpointAsync(stream, token)).Value;
        restored.StreamVersion.Should().Be(checkpoint.StreamVersion);
        restored.Payload.Should().Equal(checkpoint.Payload);
        var recovered = await after.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
        JsonSerializer.Serialize(recovered, Json).Should().Be(JsonSerializer.Serialize(records, Json));
        // The independent builders define the whole expected prefix and its canonical checkpoint.
        // Comparing only the before and after reads could preserve the same wrong pair.
        var expected = new[] { creation.DagRun!.Records.Single(), first.DagRun!.Records.Single(), joinedRecord };
        JsonSerializer.Serialize(recovered, Json).Should().Be(JsonSerializer.Serialize(expected, Json));
        restored.Payload.Should().Equal(join.DagRun!.Checkpoint.Payload);
        restored.StreamVersion.Should().Be(recovered[^1].StreamVersion);
        using var restoredDocument = JsonDocument.Parse(restored.Payload);
        var restoredSnapshot = JsonSerializer.Deserialize<DagRunSnapshotV1>(
            restoredDocument.RootElement.GetProperty("snapshot").GetRawText(), Json)!;
        restoredSnapshot.Nodes[0].State.Should().Be(DagNodeStateV1.Succeeded);
        restoredSnapshot.Nodes[0].Input!.Fingerprint.Should().Be(run.Nodes[0].Input!.Fingerprint);
        restoredSnapshot.Nodes[0].Output!.Fingerprint.Should().Be(run.Nodes[0].Output!.Fingerprint);
        restoredSnapshot.Nodes[0].Output!.Bytes.Should().Equal(run.Nodes[0].Output!.Bytes);

        (await after.ReleaseDagRunLeaseAsync(joinFence, token)).Outcome.Should().Be(DagRunLeaseOutcomeV1.Released);
        var secondFence = (await after.AcquireDagRunLeaseAsync(Request(run.RunId), token)).Fence!;
        var second = Admit(run, secondFence, 1);
        (await after.AppendAsync(second, token)).IsSuccess.Should().BeTrue();
        run = Snapshot(second);
        var replay = await after.AppendAsync(first, token);
        replay.IsSuccess.Should().BeTrue();
        replay.Value.NewVersion.Should().Be(first.DagRun!.Checkpoint.StreamVersion);

        var fact = second.DagRun!.Records[0] with { OperationId = first.DagRun.OperationId };
        var conflict = await after.AppendAsync(Batch(run, [fact], secondFence, second.OutboxRecords), token);
        conflict.IsFailure.Should().BeTrue();
        conflict.Error.Message.Should().StartWith("DAG_INTEGRITY_CONFLICT:");
        var staleRecord = new DagRunRecordV1(1, DagRunRecordKindV1.CancellationRequested, run.RunId,
            Guid.NewGuid(), run.StreamVersion.Next(), DagRunStateV1.CancellationRequested, null, [], run.UpdatedAt, null);
        var staleSnapshot = run with { StreamVersion = staleRecord.StreamVersion, State = staleRecord.State };
        var stale = await after.AppendAsync(Batch(staleSnapshot, [staleRecord], firstFence, []), token);
        stale.IsFailure.Should().BeTrue();
        stale.Error.Message.Should().StartWith("DAG_STALE_FENCE:");
        var finalRecords = await after.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
        finalRecords.Should().HaveCount(4);
        finalRecords[^1].StreamVersion.Should().Be(run.StreamVersion);
        (await after.LoadDagRunCheckpointAsync(stream, token)).Value.Payload.Should().Equal(second.DagRun.Checkpoint.Payload);
    }
}
