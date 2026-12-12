using System.Security.Cryptography;
using System.Text;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Abstractions.Providers.Dag.Internal;

namespace Orca.Verification.Stateful;

internal static class DagFixture
{
    internal static readonly Guid RunId = Id(1, 1);
    internal static readonly WorkflowStreamId Stream = WorkflowStreamId.ForDagRun(RunId);
    internal static readonly DateTimeOffset Epoch = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    internal const int NodeCount = 4;

    internal static Guid Id(int domain, int value) => new(domain, 0, 0, 0, 0, 0, 0,
        (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value);

    private static DagRunValueV1 Value() => new(true, "input", "orcacore-json-v1", "null"u8.ToArray(),
        Convert.ToHexString(SHA256.HashData("null"u8)));

    internal static DagRunSnapshotV1 Initial()
    {
        var binding = new DagRunBindingV1(DefinitionId.Parse(Id(2, 1).ToString("D")),
            DefinitionVersion.Initial, new string('A', 64));
        var graph = Enumerable.Range(0, NodeCount).Select(i =>
            new DagRunNodeV1(i, $"node-{i}", binding, "input", null, [])).ToArray();
        var states = Enumerable.Range(0, NodeCount).Select(i =>
            new DagRunNodeStateV1(i, DagNodeStateV1.Ready, null, null, null, null, Epoch, null, null)).ToArray();
        return new(RunId, new(1), new("fscheck"), new(binding, "input", graph),
            Value(), DagRunStateV1.Running, states, Epoch, Epoch, null);
    }

    internal static ProviderCommitBatch Creation(DagRunSnapshotV1 snapshot) =>
        Batch(snapshot, new(1, DagRunRecordKindV1.Created, RunId, Id(3, 0), new(1),
            DagRunStateV1.Running, snapshot, [], Epoch, null), null, []);

    internal static (ProviderCommitBatch Batch, DagRunSnapshotV1 After) Admit(
        DagRunSnapshotV1 before, DagRunFenceV1 fence, int ordinal, int operation)
    {
        var time = before.UpdatedAt.AddTicks(1);
        var child = Guid.ParseExact(Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes($"orcacore-dag-child-v1\n{RunId:D}\n{ordinal}\n")))[..32], "N");
        var node = before.Nodes[ordinal] with
        {
            State = DagNodeStateV1.StartAuthorized,
            ChildInstanceId = InstanceId.Parse(child.ToString("D")),
            Input = Value(),
            StartedAt = time
        };
        var nodes = before.Nodes.ToArray();
        nodes[ordinal] = node;
        var after = before with { StreamVersion = before.StreamVersion.Next(), Nodes = nodes, UpdatedAt = time };
        var record = new DagRunRecordV1(1, DagRunRecordKindV1.InputAdmitted, RunId, Id(3, operation),
            after.StreamVersion, DagRunStateV1.Running, null,
            [new(ordinal, node.State, node.ChildInstanceId, node.Input, null, null, node.ReadyAt, time, null)], time, null);
        var outbox = new OutboxWrite(OutboxId(operation), "dag-child-start-v1", "child"u8.ToArray())
            { DagRunOwner = RunId };
        return (Batch(after, record, fence, [outbox]), after);
    }

    internal static OutboxRecordId OutboxId(int operation) =>
        new(Id(4, operation));

    private static ProviderCommitBatch Batch(DagRunSnapshotV1 after, DagRunRecordV1 record,
        DagRunFenceV1? fence, IReadOnlyList<OutboxWrite> outbox)
    {
        // Only wire encoders are reused. Expected transitions and results are checked independently.
        var payload = DagRunStoreRules.CheckpointBytes(after);
        var checkpoint = new DagRunCheckpointV1(1, RunId, after.StreamVersion,
            DagRunStoreRules.CheckpointContentType, payload, Convert.ToHexStringLower(SHA256.HashData(payload)));
        return new()
        {
            StreamId = Stream,
            ExpectedVersion = new(record.StreamVersion.Value - 1),
            OutboxRecords = outbox,
            DagRun = new(record.OperationId, DagRunStoreRules.OperationFingerprint([record], outbox),
                fence, [record], checkpoint)
        };
    }
}
