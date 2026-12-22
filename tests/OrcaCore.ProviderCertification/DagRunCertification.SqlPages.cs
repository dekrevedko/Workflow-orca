#if ORCACORE_DAG_MAINTENANCE
using AwesomeAssertions;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static Task ExerciseSqlPrefixesAsync(IWorkflowEventStore store, Func<DagRunCheckpointV1, Task> verify,
        CancellationToken token) => DagHistoryTests.ExercisePrefixesAsync(store, verify, token);

    public sealed partial class DagHistoryTests
    {
        internal static async Task ExercisePrefixesAsync(IWorkflowEventStore store,
            Func<DagRunCheckpointV1, Task> verify, CancellationToken token)
        {
            foreach (var scenario in new[] { "success", "mapping", "child-failure", "child-cancel", "cancellation" })
            foreach (var batch in History(scenario))
            {
                var committed = await Commit(store, batch, token);
                var checkpoint = (await store.LoadDagRunCheckpointAsync(committed.StreamId, token)).Value;
                checkpoint.Payload.Should().Equal(batch.DagRun!.Checkpoint.Payload);
                await verify(checkpoint);
            }
        }
    }

    // The final two records share a receipt but land on opposite sides of a 128-record page.
    public static async Task CreatePagedCancellationAsync(IWorkflowEventStore store, CancellationToken token)
    {
        var original = Initial();
        var ordinals = Enumerable.Range(0, 129).ToArray();
        var current = original with
        {
            Graph = original.Graph with
            {
                Nodes = ordinals.Select(i => original.Graph.Nodes[0] with { Ordinal = i, NodeId = $"node-{i}" }).ToArray()
            },
            Nodes = ordinals.Select(i => original.Nodes[0] with { Ordinal = i }).ToArray()
        };
        (await store.AppendAsync(Creation(current), token)).IsSuccess.Should().BeTrue();

        for (var version = 2; version <= 128; version++)
        {
            var closing = version == 128;
            var request = Request(current.RunId) with
            {
                Purpose = closing ? DagRunLeasePurposeV1.RunCancellation : DagRunLeasePurposeV1.IntegrityReconciliation
            };
            var fence = (await store.AcquireDagRunLeaseAsync(request, token)).Fence!;
            var at = current.UpdatedAt.AddTicks(1);
            var operation = Guid.NewGuid();
            var (kind, state) = closing
                ? (DagRunRecordKindV1.CancellationRequested, DagRunStateV1.CancellationRequested)
                : version % 2 == 0
                    ? (DagRunRecordKindV1.IntegrityFaulted, DagRunStateV1.IntegrityFault)
                    : (DagRunRecordKindV1.PoisonReconciled, DagRunStateV1.Running);
            var changed = closing
                ? current.Nodes.Select(n => new DagRunNodeChangeV1(n.Ordinal, DagNodeStateV1.Cancelled, null,
                    null, null, null, n.ReadyAt, null, at)).ToArray()
                : [];
            var first = new DagRunRecordV1(1, kind, current.RunId, operation, new(version), state, null, changed, at, null);
            var after = current with { State = state, StreamVersion = first.StreamVersion, UpdatedAt = at };
            DagRunRecordV1[] records = [first];
            if (closing)
            {
                after = after with
                {
                    State = DagRunStateV1.Cancelled, StreamVersion = after.StreamVersion.Next(), CompletedAt = at,
                    Nodes = current.Nodes.Select(n => n with { State = DagNodeStateV1.Cancelled, CompletedAt = at }).ToArray()
                };
                records = [first, new(1, DagRunRecordKindV1.Terminal, after.RunId, operation, after.StreamVersion,
                    after.State, null, [], at, at)];
            }

            var result = await store.AppendAsync(Batch(after, records, fence, []), token);
            result.IsSuccess.Should().BeTrue(result.IsFailure ? result.Error.ToString() : "valid paged history");
            await store.ReleaseDagRunLeaseAsync(fence, token);
            current = after;
        }
    }
}
#endif
