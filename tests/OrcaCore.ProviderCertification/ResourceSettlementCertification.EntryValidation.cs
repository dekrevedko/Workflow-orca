using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private sealed class GovernanceReadProbe(ICheckpointGuardedResourceGovernanceStore inner) : ICheckpointGuardedResourceGovernanceStore
    {
        internal Func<ResourceGovernanceHead, CancellationToken, ValueTask>? AfterLatest;
        public async ValueTask<ResourceGovernanceHead> LoadLatestAsync(ResourceGovernancePartitionId partition, CancellationToken ct = default)
        {
            var actual = await inner.LoadLatestAsync(partition, ct);
            if (AfterLatest is { } observe) await observe(actual, ct);
            return actual;
        }
        public ValueTask<ResourceGovernanceStream> LoadAsync(ResourceGovernancePartitionId partition, CancellationToken ct = default) => inner.LoadAsync(partition, ct);
        public ValueTask<ResourceGovernanceAppendResult> AppendAsync(ResourceGovernancePartitionId partition, long version, IReadOnlyList<ResourceGovernanceRecord> records, CancellationToken ct = default) => inner.AppendAsync(partition, version, records, ct);
        public ValueTask<ResourceGovernanceAppendResult> AppendIfCurrentAsync(ResourceGovernancePartitionId partition, long version, IReadOnlyList<ResourceGovernanceRecord> records, IReadOnlyDictionary<InstanceId, long> checkpoints, CancellationToken ct = default) => inner.AppendIfCurrentAsync(partition, version, records, checkpoints, ct);
        public ValueTask<ResourceGovernanceAppendResult> AppendIfWorkflowHeadCurrentAsync(
            ResourceGovernancePartitionId partition, long expected, IReadOnlyList<ResourceGovernanceRecord> records,
            InstanceId instance, long workflowVersion, CancellationToken ct) =>
            inner.AppendIfWorkflowHeadCurrentAsync(partition, expected, records, instance, workflowVersion, ct);

    }
    private static async Task EntryValidationFailureAsync(Fixture f)
    {
        var actor = f.Actor(); await PrepareRequiredAdmissionAsync(f, actor);
        Assert.NotNull(f.GovernanceProbe); Assert.Same(f.GovernanceProbe, actor.Host.GetRequiredService<IDurableResourceGovernanceStore>());
        var tagged = new AsyncLocal<bool>(); var once = 0;
        var observedRead = new TaskCompletionSource<ResourceGovernanceHead>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var injected = new IOException("R05 actual final ownership provider read failed after its deadline.");
        f.BeforeBodyFactory = () => tagged.Value = true;
        f.GovernanceProbe.AfterLatest = async (actual, ct) =>
        {
            if (!tagged.Value || Interlocked.Exchange(ref once, 1) != 0) return;
            observedRead.TrySetResult(actual); await releaseRead.Task.WaitAsync(ct); throw injected;
        };
        var beforeW = await f.VersionAsync(); var beforeG = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        var running = Task.Run(() => actor.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct), f.Ct); f.Tasks.Add(running);
        try
        {
            await AwaitSignalAsync(f, observedRead.Task, running, "R05.ActualFinalOwnershipRead: only the post-factory provider read may reach the injected fault");
            var actualRead = await observedRead.Task; Assert.Equal(beforeG.Version, actualRead.Version); Assert.Equal(beforeG.Record!.Checksum, actualRead.Record!.Checksum);
            Assert.Equal(0, f.OwnerCalls); Assert.True(actor.CommandRuntime.HasRunningStep(f.Owner));
            f.Clock.Advance(Timeout); Assert.False(running.IsCompleted); Assert.Null(f.FirstAuthorTask);
            releaseRead.TrySetResult(); var surfaced = await Record.ExceptionAsync(async () => { _ = await running; });
            await f.ObserveAsync("pre-author-provider-fault-after-actual-deadline-winner");
            Assert.True(ReferenceEquals(injected, surfaced),
                "R05.PreEntryProviderFaultIsNotStepTimeout: draining a leased deadline must surface the exact infrastructure failure before any author invocation");
            Assert.Equal(beforeW, await f.VersionAsync()); Assert.Equal(beforeG.Version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
            Assert.Equal(0, f.OwnerCalls); Assert.DoesNotContain(await f.HistoryAsync(), row => row is WorkflowStepFailedEvent or WorkflowTerminalEvent);
            Assert.Equal(0, actor.CommandRuntime.Admissions.Count);
            f.BeforeBodyFactory = null; f.GovernanceProbe.AfterLatest = null;
            for (var turn = 0; turn < 16 && (await f.CheckpointAsync()).Status != WorkflowInstanceStatus.Failed; turn++)
                await actor.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct);
            Assert.Equal(WorkflowInstanceStatus.Failed, (await f.CheckpointAsync()).Status);
            Assert.Equal(0, f.OwnerCalls); await QueueRivalAsync(f); await ConfirmNoEntryAsync(f);
        }
        finally
        {
            releaseRead.TrySetResult(); f.BeforeBodyFactory = null; f.GovernanceProbe.AfterLatest = null;
            try { await running; } catch (Exception) { }
        }
    }
}
