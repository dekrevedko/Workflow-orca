using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

// For provider-native fixtures that inject retained data or hold database row locks.
public static class GroupedContinuationProbe
{
    public static ProviderCommitBatch Batch(InstanceId id, string execution, params OutboxWrite[] rows) => new()
    {
        StreamId = new(id),
        ExpectedVersion = StreamVersion.Empty,
        Activation = new WorkerActivation(execution, execution, []),
        OutboxRecords = rows.Select(row => row with { WorkerInstanceId = id.Value }).ToArray()
    };

    public static async Task AssertMismatchAsync(IServiceProvider services, string execution, CancellationToken token)
    {
        var backlog = Assert.IsAssignableFrom<IWorkerBacklog>(services.GetRequiredService<IWorkflowEventStore>());
        var worker = Request(services, execution, 1, 0, 1, 1).Capabilities!;
        var groups = await backlog.ReadBacklogAsync(worker, 10, token);
        Assert.Contains(groups, group => group is { Lane: OutboxKinds.Continue, Key: "target-mismatch", Eligible: false, Pending: > 0 });
    }

    public static OutboxClaimRequest Request(IServiceProvider services, string execution,
        int workers, int extras, int perInstance, int maxCount, bool grouped = true, string? destination = null)
    {
        var incarnation = services.GetRequiredService<IWorkflowContractCatalog>().Incarnation;
        return new OutboxClaimRequest(maxCount, default, TimeSpan.FromMinutes(5))
        {
            Capabilities = new WorkerCapabilities(incarnation, new HashSet<string>(),
                new HashSet<string> { execution }, new HashSet<string>(), new HashSet<string>())
                { Destination = destination },
            KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue),
            Grouping = grouped ? new ContinuationClaimBudget(workers, extras, perInstance) : null
        };
    }
}
