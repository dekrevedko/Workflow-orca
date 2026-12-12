using System.Reflection;
using System.Security.Cryptography;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Hosting;

internal static class JoinCases
{
    private sealed record ChildFact(int StatusTag, WorkflowInstanceStatus Status, int OriginTag,
        string? Origin, int OutputTag);

    private static readonly Guid RunId = Guid.Parse("01900000-0000-7000-8000-00000000000e");
    private static readonly DateTimeOffset CreatedAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly Type Coordinator = typeof(DurableEngineHostOptions).Assembly.GetType(
        "OrcaCore.Durable.Hosting.Dag.DurableDagChildCoordinator", throwOnError: true)!;
    private static readonly MethodInfo Join = FindCoordinatorMethod("Join");
    private static readonly MethodInfo ValidateJoined = FindCoordinatorMethod("ValidateJoined");
    private static readonly Type FactType = ValidateJoined.GetParameters()[1].ParameterType;
    private static readonly Type OriginType = Nullable.GetUnderlyingType(
        FactType.GetProperty("CancellationOrigin")!.PropertyType)!;

    internal static IEnumerable<(int[] Input, int[] Expected)> Cases()
    {
        ChildFact[] facts =
        [
            new(0, WorkflowInstanceStatus.Completed, 0, null, 0),
            new(0, WorkflowInstanceStatus.Completed, 0, null, 1),
            new(0, WorkflowInstanceStatus.Completed, 0, null, 2),
            new(0, WorkflowInstanceStatus.Completed, 0, null, 3),
            new(1, WorkflowInstanceStatus.Failed, 0, null, 0),
            new(2, WorkflowInstanceStatus.TimedOut, 0, null, 0),
            new(3, WorkflowInstanceStatus.Terminated, 0, null, 0),
            new(4, WorkflowInstanceStatus.Cancelled, 1, "Independent", 0),
            new(4, WorkflowInstanceStatus.Cancelled, 2, "OwningDag", 0),
            new(4, WorkflowInstanceStatus.Cancelled, 3, "LegacyUnknown", 0)
        ];

        foreach (var barrier in new[] { 0, 1 })
        foreach (var first in facts)
        {
            var admitted = CreateAdmittedRun(Output(first.OutputTag)?.ContractKey);
            if (barrier == 1)
                admitted = Cancel(admitted);

            var (committed, joinCount) = CommitFirstJoin(admitted, first);
            var initial = Outcome(committed is null ? 0 : 1, joinCount, committed?.Nodes[0]);
            yield return ([3, 0, barrier, first.StatusTag, first.OriginTag, first.OutputTag], initial);
            if (committed is null)
                continue;

            for (var replayBarrier = barrier; replayBarrier <= 1; replayBarrier++)
            {
                var current = barrier == 0 && replayBarrier == 1 ? Cancel(committed) : committed;
                foreach (var observed in facts)
                {
                    // Replay validates the committed node against the fresh child fact.
                    // The coordinator calls this same method before returning Existing.
                    var decision = ReplayMatches(current.Nodes[0], observed) ? 2 : 0;
                    yield return ([
                        3, 1, barrier, first.StatusTag, first.OriginTag, first.OutputTag,
                        replayBarrier, observed.StatusTag, observed.OriginTag, observed.OutputTag
                    ], [.. initial, .. Outcome(decision, joinCount, current.Nodes[0])]);
                }
            }
        }
    }

    private static MethodInfo FindCoordinatorMethod(string name) =>
        Coordinator.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new MissingMethodException(Coordinator.FullName, name);

    internal static void VerifyRecoveredOutput(DagRunNodeStateV1 node, DagRunValueV1 output)
    {
        object Fact(DagRunValueV1 value) => Activator.CreateInstance(FactType, WorkflowInstanceStatus.Completed, value, null)!;
        ValidateJoined.Invoke(null, [node, Fact(output)]);
        var bytes = "99999"u8.ToArray();
        var other = new DagRunValueV1(true, output.ContractKey, output.CodecFormat, bytes,
            Convert.ToHexString(SHA256.HashData(bytes)));
        try { ValidateJoined.Invoke(null, [node, Fact(other)]); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { return; }
        throw new InvalidDataException("A different output matched a restored join.");
    }

    private static object ToProductionFact(ChildFact fact)
    {
        var origin = fact.Origin is null ? null : Enum.Parse(OriginType, fact.Origin);
        return Activator.CreateInstance(FactType, fact.Status, Output(fact.OutputTag), origin)
            ?? throw new InvalidOperationException("Could not construct the authoritative child fact.");
    }

    private static (DagRunSnapshotV1? Snapshot, int JoinCount) CommitFirstJoin(DagRunSnapshotV1 run,
        ChildFact fact)
    {
        IReadOnlyList<DagRunRecordV1> records;
        try
        {
            records = (IReadOnlyList<DagRunRecordV1>)Join.Invoke(
                null, [run, 0, ToProductionFact(fact), run.UpdatedAt.AddSeconds(1)])!;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is InvalidDataException)
        {
            return (null, 0);
        }

        var committed = records.Aggregate(run, static (snapshot, record) => DagRunStateReducer.Apply(snapshot, record));
        if (committed.Nodes[1] != run.Nodes[1] || committed.State != run.State)
            throw new InvalidDataException("Joining the first child changed the admitted sibling or run state.");
        return (committed, records.Count(record => record.Kind == DagRunRecordKindV1.ChildJoined));
    }

    private static bool ReplayMatches(DagRunNodeStateV1 saved, ChildFact fact)
    {
        try
        {
            ValidateJoined.Invoke(null, [saved, ToProductionFact(fact)]);
            return true;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is InvalidDataException)
        {
            return false;
        }
    }

    private static DagRunSnapshotV1 CreateAdmittedRun(string? outputContract)
    {
        var binding = new DagRunBindingV1(DefinitionId.Parse("01900000-0000-7000-8000-00000000000b"),
            DefinitionVersion.Initial, new string('A', 64));
        var graph = new DagRunGraphV1(binding, "input",
        [
            new(0, "joining", binding, "input", outputContract, []),
            new(1, "sibling", binding, "input", null, [])
        ]);
        var input = Value("input", "41"u8.ToArray());
        var nodes = graph.Nodes.Select(node => new DagRunNodeStateV1(node.Ordinal, DagNodeStateV1.StartAuthorized,
            InstanceId.Parse(DagRunStateReducer.ChildId(RunId, node.Ordinal).ToString("D")), input, null, null,
            CreatedAt, CreatedAt, null)).ToArray();
        return new(RunId, new StreamVersion(3), new("join-comparison"), graph, input, DagRunStateV1.Running,
            nodes, CreatedAt, CreatedAt, null);
    }

    private static DagRunSnapshotV1 Cancel(DagRunSnapshotV1 run)
    {
        var changes = run.Nodes.Where(node => node.State == DagNodeStateV1.StartAuthorized)
            .Select(node => new DagRunNodeChangeV1(node.Ordinal, DagNodeStateV1.CancellationRequested,
                node.ChildInstanceId, null, null, null, node.ReadyAt, node.StartedAt, null)).ToArray();
        var barrier = new DagRunRecordV1(1, DagRunRecordKindV1.CancellationRequested, run.RunId,
            Guid.CreateVersion7(), run.StreamVersion.Next(), DagRunStateV1.CancellationRequested,
            null, changes, run.UpdatedAt.AddSeconds(1), null);
        return DagRunStateReducer.Apply(run, barrier);
    }

    private static DagRunValueV1? Output(int tag) => tag switch
    {
        0 => null,
        1 => Value("out", "42"u8.ToArray()),
        2 => Value("out", "43"u8.ToArray()),
        3 => Value("alternate-out", "42"u8.ToArray()),
        _ => throw new ArgumentOutOfRangeException(nameof(tag))
    };

    private static DagRunValueV1 Value(string contract, byte[] bytes) =>
        new(true, contract, "orcacore-json-v1", bytes, Convert.ToHexString(SHA256.HashData(bytes)));

    private static int[] Outcome(int decision, int joinCount, DagRunNodeStateV1? saved)
    {
        if (saved is null)
            return [decision, joinCount, 0, 0, 0];

        var state = saved.State switch
        {
            DagNodeStateV1.Succeeded => 1,
            DagNodeStateV1.Failed => 2,
            DagNodeStateV1.Cancelled => 3,
            _ => throw new InvalidDataException($"Unexpected joined state {saved.State}.")
        };
        var failure = saved.FailureCode switch
        {
            null => 0,
            "CHILD_FAILED" => 1,
            "CHILD_TIMED_OUT" => 2,
            "CHILD_TERMINATED" => 3,
            "CHILD_CANCELLED" => 4,
            _ => throw new InvalidDataException($"Unexpected join failure code {saved.FailureCode}.")
        };
        var output = saved.Output switch
        {
            null => 0,
            { ContractKey: "out", Bytes: [52, 50] } => 1,
            { ContractKey: "out", Bytes: [52, 51] } => 2,
            { ContractKey: "alternate-out", Bytes: [52, 50] } => 3,
            _ => throw new InvalidDataException("Unexpected joined output.")
        };
        return [decision, joinCount, state, failure, output];
    }
}
