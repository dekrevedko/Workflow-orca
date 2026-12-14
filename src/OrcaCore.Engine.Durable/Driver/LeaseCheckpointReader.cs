using System.Runtime.CompilerServices;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Engine.Durable.Driver;

/// <summary>Reads the exact discovery set in order, including terminal tombstones.</summary>
internal static class LeaseCheckpointReader
{
    internal static async IAsyncEnumerable<(WorkflowProjectionSnapshot Workflow, CheckpointWrite Checkpoint)> ReadAsync(
        IWorkflowEventStore store,
        IEnumerable<WorkflowProjectionSnapshot> candidates,
        Func<InstanceId[], CancellationToken, Task<CheckpointWrite[]>>? batch,
        [EnumeratorCancellation] CancellationToken token)
    {
        // Never bypass a decorated or substituted event store.
        if (batch is null || !ReferenceEquals(batch.Target, store))
        {
            foreach (var workflow in candidates)
            {
                var read = await store.LoadCheckpointAsync(workflow.InstanceId, token).ConfigureAwait(false);
                if (read.HasValue) yield return (workflow, read.Value);
            }
            yield break;
        }

        foreach (var page in candidates.Chunk(128))
        {
            token.ThrowIfCancellationRequested();
            var ids = page.Select(row => row.InstanceId).ToArray();
            // The query and reader finish before any nested lookup or mutation.
            var found = (await batch(ids, token).ConfigureAwait(false)).ToDictionary(row => row.InstanceId);
            foreach (var workflow in page)
            {
                token.ThrowIfCancellationRequested();
                if (found.TryGetValue(workflow.InstanceId, out var checkpoint))
                    yield return (workflow, checkpoint);
            }
        }
    }
}
