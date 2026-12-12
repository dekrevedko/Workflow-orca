using System.Security.Cryptography;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using static OrcaCore.Abstractions.Providers.Dag.Internal.DagRunStoreRules;

internal static class FenceCases
{
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    private static DagRunCheckpointV1 Checkpoint(DagRunSnapshotV1 snapshot)
    {
        var bytes = CheckpointBytes(snapshot);
        return new(1, snapshot.RunId, snapshot.StreamVersion, CheckpointContentType, bytes, Hash(bytes));
    }

    private static DagRunStoredState Initial()
    {
        var binding = new DagRunBindingV1(DefinitionId.Parse("01900000-0000-7000-8000-00000000000b"),
            DefinitionVersion.Initial, new string('A', 64));
        var graph = new DagRunGraphV1(binding, "input", [new(0, "a", binding, "input", null, [])]);
        var bytes = "null"u8.ToArray();
        var input = new DagRunValueV1(true, "input", "orcacore-json-v1", bytes,
            Convert.ToHexString(SHA256.HashData(bytes)));
        var snapshot = new DagRunSnapshotV1(Id(10), new(1), new("run"), graph, input, DagRunStateV1.Running,
            [new(0, DagNodeStateV1.Ready, null, null, null, null, Epoch, null, null)], Epoch, Epoch, null);
        return new() { Snapshot = snapshot, Checkpoint = Checkpoint(snapshot), LastOperationalAt = Epoch };
    }

    // An integrity mutation keeps a live node, avoiding terminal closure or an outbox dependency.
    private static ProviderCommitBatch Mutation(DagRunSnapshotV1 before, DagRunFenceV1 ticket, int index)
    {
        var fault = before.State == DagRunStateV1.Running;
        var after = before with
        {
            StreamVersion = before.StreamVersion.Next(),
            State = fault ? DagRunStateV1.IntegrityFault : DagRunStateV1.Running
        };
        var record = new DagRunRecordV1(1, fault ? DagRunRecordKindV1.IntegrityFaulted :
            DagRunRecordKindV1.PoisonReconciled, before.RunId, Id(100 + index), after.StreamVersion,
            after.State, null, [], Epoch, null);
        var batch = new ProviderCommitBatch
        {
            StreamId = WorkflowStreamId.ForDagRun(before.RunId),
            ExpectedVersion = before.StreamVersion,
            DagRun = new(record.OperationId, OperationFingerprint([record], []), ticket, [record], Checkpoint(after))
        };
        ValidateBatch(batch);
        return batch;
    }

    internal static int[] Observe(int[] trace)
    {
        var state = Initial();
        long sequence = 0;
        ProviderCommitBatch? receipt = null;
        var output = new List<int>();
        for (var i = 0; i < trace.Length; i += 3)
        {
            var kind = trace[i];
            var who = trace[i + 1];
            var token = who switch { 3 => 1, 4 => 2, _ => who };
            var owner = who switch { 3 => 2, 4 => 1, _ => who };
            var requestId = who is 3 or 4 ? 1 : who;
            var now = Epoch.AddSeconds(trace[i + 2]);
            var ticket = new DagRunFenceV1(state.Snapshot.RunId, Id(owner), token, Id(20 + requestId));
            var request = new DagRunLeaseRequestV1(ticket.RunId, ticket.OwnerId, ticket.RequestId,
                DagRunLeasePurposeV1.IntegrityReconciliation, ticket.Token, TimeSpan.FromSeconds(5));
            DagRunLeaseResultV1? lease = null;
            int response = 0;
            switch (kind)
            {
                case 0: lease = Acquire(state, request with { ExpectedFence = null }, now, () => ++sequence); break;
                case 1: lease = Renew(state, request, now); break;
                case 2: lease = Release(state, ticket, now); break;
                case 3:
                case 4:
                    var batch = kind == 3 ? Mutation(state.Snapshot, ticket, i)
                        : receipt ?? throw new InvalidOperationException("Missing replay receipt");
                    var result = Append(state, batch, now, 1, out var updated);
                    if (result.IsFailure)
                    {
                        var message = result.Error.Message;
                        if (kind == 4 || !(message.StartsWith("DAG_STALE_FENCE:", StringComparison.Ordinal) ||
                            message.StartsWith("DAG_TURN_ALREADY_COMMITTED:", StringComparison.Ordinal)))
                            throw new InvalidDataException(message);
                        response = message.StartsWith("DAG_STALE_FENCE:", StringComparison.Ordinal) ? -1 : -2;
                    }
                    else
                    {
                        receipt ??= batch;
                        response = checked((int)result.Value.NewVersion.Value);
                    }
                    state = updated!;
                    break;
                default: throw new InvalidDataException("Unknown action");
            }
            var active = state.ActiveRequest is Guid key ? state.Requests[key] : null;
            if (lease is not null)
            {
                response = (int)lease.Outcome;
                var granted = lease.Outcome == DagRunLeaseOutcomeV1.Granted;
                var exact = granted || lease.Outcome == DagRunLeaseOutcomeV1.Released;
                if (lease.CurrentVersion != state.Snapshot.StreamVersion ||
                    lease.Fence != (exact ? ticket : null) ||
                    lease.ExpiresAt != (granted ? active?.ExpiresAt : null) ||
                    lease.HardDeadline != (granted ? active?.HardDeadline : null) ||
                    lease.QueueSequence != (exact || lease.Outcome == DagRunLeaseOutcomeV1.Queued ? requestId : (long?)null))
                    throw new InvalidDataException($"Fence mismatch at step {i / 3} for {string.Join(',', trace)}.");
            }
            output.AddRange([(int)state.Fence, active is null ? 0 : active.OwnerId == Id(1) ? 1 : 2,
                (int)state.Snapshot.StreamVersion.Value, (int)(state.LastOperationalAt - Epoch).TotalSeconds,
                active is null ? 0 : (int)(active.ExpiresAt!.Value - Epoch).TotalSeconds, response]);
        }
        return output.ToArray();
    }

    // Triples are action (acquire, renew, release, append, replay), caller, sampled seconds.
    private static IEnumerable<int[]> Traces()
    {
        // Retrying a live grant returns it unchanged. A consumed request cannot be granted again.
        yield return [0, 1, 0, 3, 1, 1, 0, 2, 15, 2, 1, 2, 0, 2, 18];
        yield return [0, 1, 0, 0, 2, 5, 0, 2, 10];
        // Replay the original operation after the second owner committed a newer version.
        yield return [0, 1, 0, 3, 1, 1, 0, 2, 5, 3, 2, 5, 4, 1, 9];
        foreach (var time in new[] { 0, 1, 4, 5, 6, 14, 15, 16 })
            foreach (var caller in new[] { 1, 2, 3, 4 })
            {
                yield return [0, 1, 0, 0, 2, time, 3, caller, time, 3, caller, time, 1, caller, time];
                yield return [0, 1, 0, 1, 1, 4, 1, 1, 8, 1, 1, 12, 1, 1, time, 3, caller, time, 0, 2, 15, 3, caller, 16];
                yield return [0, 1, 0, 3, 1, 0, 0, 2, 1, 2, 1, 2, 0, 2, 2, 2, 1, time, 4, 1, 20, 3, caller, time];
                yield return [0, 1, 0, 1, caller, time, 2, caller, time, 0, 2, time, 3, 1, 0, 3, 2, 0];
            }
    }

    internal static IEnumerable<(int[] Input, int[] Expected)> Cases()
    {
        foreach (var trace in Traces())
            yield return ([5, .. trace], Observe(trace));
    }
}
