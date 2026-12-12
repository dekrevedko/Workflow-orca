using System.Security.Cryptography;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers.Dag.Internal;

internal static class SchedulerRecovery
{
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;
    private static readonly DagRunBindingV1 Binding = new(DefinitionId.Parse("01900000-0000-7000-8000-00000000000b"), DefinitionVersion.Initial, new string('A', 64));
    private static readonly byte[] Bytes = "null"u8.ToArray();
    private static readonly DagRunValueV1 Value = new(true, "input", "orcacore-json-v1", Bytes, Convert.ToHexString(SHA256.HashData(Bytes)));
    private static Guid Id(int id) => Guid.Parse($"00000000-0000-0000-0000-{id:D12}");

    internal static IEnumerable<(int[] Input, int[] Expected)> Cases()
    {
        // The reducer authoritatively validates run state and lowest ready ordinal.
        // Capacity is deliberately never exhausted here; host admission owns it.
        for (var run = 0; run <= 1; run++)
            for (var mask = 0; mask < 27; mask++)
            {
                var graph = new DagRunGraphV1(Binding, "input", Enumerable.Range(0, 3)
                    .Select(i => new DagRunNodeV1(i, $"node-{i}", Binding, "input", null, [])).ToArray());
                var states = Enumerable.Range(0, 3).Select(i => ((mask / (i == 0 ? 1 : i == 1 ? 3 : 9)) % 3) switch
                {
                    0 => DagNodeStateV1.Ready,
                    1 => DagNodeStateV1.StartAuthorized,
                    _ => DagNodeStateV1.Succeeded
                }).ToArray();
                var nodes = states.Select((s, i) => new DagRunNodeStateV1(i, s,
                    s == DagNodeStateV1.Ready ? null : InstanceId.Parse(DagRunStateReducer.ChildId(Id(1), i).ToString("D")),
                    s == DagNodeStateV1.Ready ? null : Value, null, null, Epoch,
                    s == DagNodeStateV1.Ready ? null : Epoch, s == DagNodeStateV1.Succeeded ? Epoch : null)).ToArray();
                var snapshot = new DagRunSnapshotV1(Id(1), new(1), new("test"), graph, Value, (DagRunStateV1)run, nodes, Epoch, Epoch, null);
                var accepted = new List<int>();
                foreach (var n in nodes.Where(n => n.State == DagNodeStateV1.Ready))
                {
                    var change = new DagRunNodeChangeV1(n.Ordinal, DagNodeStateV1.StartAuthorized,
                        InstanceId.Parse(DagRunStateReducer.ChildId(Id(1), n.Ordinal).ToString("D")), Value, null, null, n.ReadyAt, Epoch.AddSeconds(1), null);
                    var record = new DagRunRecordV1(1, DagRunRecordKindV1.InputAdmitted, Id(1), Id(99), new(2),
                        snapshot.State, null, [change], Epoch.AddSeconds(1), null);
                    try { _ = DagRunStateReducer.Apply(snapshot, record); accepted.Add(n.Ordinal); } catch (InvalidDataException) { }
                }
                if (accepted.Count > 1) throw new InvalidOperationException("Reducer accepted multiple lowest ready nodes.");
                yield return ([2, run, 10, 0, 3, .. states.Select(s => (int)s), 0, 0, 0], [accepted.Count == 0 ? -1 : accepted[0]]);
            }
        int[][][] graphs = [[[], [0], [1]], [[], [0], [0, 1]], [[], [], [0, 1]], [[]]];
        foreach (var graph in graphs)
        {
            // All prefixes of successful, failed, cancelled and integrity-recovery histories,
            // plus invalid versions, identities, times and out-of-order admissions.
            int[][] histories =
            [
                [0, 1, 0, 3, 0, 1, 1, 3, 3, 1, 2, 3, 6, 5],
                [0, 1, 0, 3, 1, 5],
                [0, 1, 0, 3, 0, 5],
                [0, 1, 0, 3, 0, 5, 6],
                [0, 2, 0, 5],
                [0, 4, 5],
                [0, 1, 0, 4, 4], // second barrier with a child still awaiting cancellation
                [0, 1, 0, 4, 6, 4], // empty cancellation change set while faulted
                [0, 1, 0, 4, 3, 2, 5],
                [0, 6, 7, 1, 0, 3, 0, 1, 1, 3, 3, 1, 2, 3, 6, 5],
                [1, 0], [0, 0], [0, 1, 1], [0, 3, 0], [0, 5], [0, 7],
                [0, 1, 0, 3, 0, 3, 0]
            ];
            foreach (var history in histories)
            {
                var records = new List<int[]>();
                for (var i = 0; i < history.Length;)
                {
                    int kind = history[i++], arg = kind is 1 or 2 or 3 ? history[i++] : 0;
                    if ((kind is 1 or 2 && arg >= graph.Length) || (kind == 3 && arg / 3 >= graph.Length))
                        break;
                    records.Add([1, records.Count + 1, records.Count + 1, kind, arg]);
                }
                for (var count = 0; count <= records.Count; count++)
                {
                    var prefix = records.Take(count).Select(x => x.ToArray()).ToArray();
                    yield return Make(graph, prefix);
                    if (count > 1)
                    {
                        foreach (var mutation in new[] { 0, 1, 2 })
                        {
                            var bad = prefix.Select(x => x.ToArray()).ToArray();
                            bad[^1][mutation] = mutation == 0 ? 2 : mutation == 1 ? 1 : 0;
                            yield return Make(graph, bad);
                        }
                    }
                }
            }
        }
    }

    internal static (int[], int[]) Make(int[][] deps, int[][] records)
    {
        var input = new List<int> { 4, deps.Length };
        foreach (var row in deps) { input.Add(row.Length); input.AddRange(row); }
        foreach (var record in records) input.AddRange(record);
        try
        {
            var graph = new DagRunGraphV1(Binding, "input", deps.Select((d, i) => new DagRunNodeV1(i, $"node-{i}", Binding, "input", null, d)).ToArray());
            DagRunSnapshotV1? state = null;
            var applied = new List<DagRunRecordV1>();
            var snapshots = new List<DagRunSnapshotV1>();
            foreach (var rec in records)
            {
                var runId = Id(rec[0]); var time = Epoch.AddSeconds(rec[2]);
                var kind = (DagRunRecordKindV1)rec[3]; var arg = rec[4];
                DagRunSnapshotV1? creation = null;
                var changes = new List<DagRunNodeChangeV1>();
                var runState = state?.State ?? DagRunStateV1.Running;
                DateTimeOffset? completed = null;
                if (kind == DagRunRecordKindV1.Created)
                {
                    var nodes = graph.Nodes.Select(n => new DagRunNodeStateV1(n.Ordinal,
                        n.DirectDependencies.Count == 0 ? DagNodeStateV1.Ready : DagNodeStateV1.Pending,
                        null, null, null, null, n.DirectDependencies.Count == 0 ? time : null, null, null)).ToArray();
                    creation = new(runId, new(rec[1]), new("test"), graph, Value, DagRunStateV1.Running, nodes, time, time, null);
                    runState = DagRunStateV1.Running;
                }
                else if (state is not null)
                {
                    if (kind == DagRunRecordKindV1.InputAdmitted)
                    {
                        var n = state.Nodes[arg];
                        changes.Add(new(arg, DagNodeStateV1.StartAuthorized,
                        InstanceId.Parse(DagRunStateReducer.ChildId(state.RunId, arg).ToString("D")), Value, null, null, n.ReadyAt, time, null));
                    }
                    else if (kind is DagRunRecordKindV1.MappingFailed or DagRunRecordKindV1.ChildJoined)
                    {
                        var ordinal = kind == DagRunRecordKindV1.ChildJoined ? arg / 3 : arg;
                        var n = state.Nodes[ordinal];
                        var outcome = kind == DagRunRecordKindV1.MappingFailed ? DagNodeStateV1.Failed : (arg % 3) switch
                        {
                            0 => DagNodeStateV1.Succeeded,
                            1 => DagNodeStateV1.Failed,
                            _ => DagNodeStateV1.Cancelled
                        };
                        var failure = outcome != DagNodeStateV1.Failed ? null :
                            kind == DagRunRecordKindV1.MappingFailed ? "DAG_INPUT_MAPPING_INVALID" : "CHILD_FAILED";
                        changes.Add(new(ordinal, outcome, n.ChildInstanceId, null, null, failure, n.ReadyAt, n.StartedAt, time));
                        if (state.State != DagRunStateV1.CancellationRequested)
                        {
                            var descendants = new HashSet<int> { ordinal };
                            bool added;
                            do
                            {
                                added = false;
                                foreach (var node in graph.Nodes)
                                    if (node.DirectDependencies.Any(descendants.Contains))
                                        added |= descendants.Add(node.Ordinal);
                            } while (added);
                            foreach (var other in state.Nodes.Where(x => x.Ordinal != ordinal && x.State is DagNodeStateV1.Pending or DagNodeStateV1.Ready))
                            {
                                if (outcome == DagNodeStateV1.Succeeded && other.State == DagNodeStateV1.Pending &&
                                    graph.Nodes[other.Ordinal].DirectDependencies.All(d => d == ordinal || state.Nodes[d].State == DagNodeStateV1.Succeeded))
                                    changes.Add(new(other.Ordinal, DagNodeStateV1.Ready, null, null, null, null, time, null, null));
                                else if (outcome != DagNodeStateV1.Succeeded && descendants.Contains(other.Ordinal))
                                    changes.Add(new(other.Ordinal, DagNodeStateV1.DependencyBlocked, null, null, null, "DEPENDENCY_BLOCKED", other.ReadyAt, null, time));
                            }
                        }
                    }
                    else if (kind == DagRunRecordKindV1.CancellationRequested)
                    {
                        runState = DagRunStateV1.CancellationRequested;
                        foreach (var n in state.Nodes.Where(n => n.State is DagNodeStateV1.Pending or DagNodeStateV1.Ready or DagNodeStateV1.StartAuthorized))
                        {
                            var started = n.State == DagNodeStateV1.StartAuthorized;
                            changes.Add(new(n.Ordinal, started ? DagNodeStateV1.CancellationRequested : DagNodeStateV1.Cancelled,
                                n.ChildInstanceId, null, null, null, n.ReadyAt, n.StartedAt, started ? null : time));
                        }
                    }
                    else if (kind == DagRunRecordKindV1.Terminal)
                    {
                        runState = state.State == DagRunStateV1.CancellationRequested ? DagRunStateV1.Cancelled :
                            state.Nodes.All(n => n.State == DagNodeStateV1.Succeeded) ? DagRunStateV1.Succeeded : DagRunStateV1.Failed;
                        completed = time;
                    }
                    else if (kind == DagRunRecordKindV1.IntegrityFaulted) runState = DagRunStateV1.IntegrityFault;
                    else if (kind == DagRunRecordKindV1.PoisonReconciled)
                        runState = state.Nodes.Any(n => n.State is DagNodeStateV1.Cancelled or DagNodeStateV1.CancellationRequested)
                            ? DagRunStateV1.CancellationRequested : DagRunStateV1.Running;
                }
                var record = new DagRunRecordV1(1, kind, runId, Id(100 + applied.Count), new(rec[1]), runState,
                    creation, changes.OrderBy(c => c.Ordinal).ToArray(), time, completed);
                state = DagRunStateReducer.Apply(state, record);
                applied.Add(record);
                snapshots.Add(state);
            }
            // Restore every prefix checkpoint and replay the remaining records. Compare
            // canonical bytes so business values and coordinates are included as well.
            for (var split = 0; split < snapshots.Count; split++)
            {
                var saved = snapshots[split];
                var payload = DagRunStoreRules.CheckpointBytes(saved);
                var checkpoint = new DagRunCheckpointV1(1, saved.RunId, saved.StreamVersion,
                    DagRunStoreRules.CheckpointContentType, payload, Convert.ToHexStringLower(SHA256.HashData(payload)));
                DagRunSnapshotV1 resumed;
                try { resumed = DagRunStoreRules.ReadCheckpoint(checkpoint); }
                catch (Exception ex) { throw new Exception("Checkpoint restore failed for an accepted prefix.", ex); }
                try { foreach (var record in applied.Skip(split + 1)) resumed = DagRunStateReducer.Apply(resumed, record); }
                catch (Exception ex) { throw new Exception("Checkpoint suffix replay failed for an accepted history.", ex); }
                if (!DagRunStoreRules.CheckpointBytes(resumed).AsSpan().SequenceEqual(DagRunStoreRules.CheckpointBytes(state!)))
                    throw new Exception("Checkpoint replay diverged from full reduction.");
            }
            return (input.ToArray(), state is null ? [] : [records[^1][0], (int)state.StreamVersion.Value,
                 (int)(state.UpdatedAt - Epoch).TotalSeconds, (int)state.State, .. state.Nodes.Select(n => (int)n.State)]);
        }
        catch (InvalidDataException)
        {
            return (input.ToArray(), [-1]);
        }
    }
}
