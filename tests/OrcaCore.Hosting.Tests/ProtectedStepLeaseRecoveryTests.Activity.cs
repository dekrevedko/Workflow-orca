using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting.Services;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed partial class ProtectedStepLeaseRecoveryTests
{
    [Theory(Explicit = true)]
    [Trait("AC", "AC-650")]
    [InlineData("Killed")]
    [InlineData("LateReturn")]
    [Trait(Traits.Container, "PostgreSql")]
    public Task PostgreSqlLostActivity(string schedule) => RunAsync("PostgreSql", schedule, "");

    [Theory(Explicit = true)]
    [Trait("AC", "AC-650")]
    [InlineData("Killed")]
    [InlineData("LateReturn")]
    [Trait(Traits.Container, "SqlServer")]
    public Task SqlServerLostActivity(string schedule) => RunAsync("SqlServer", schedule, "");

    private static async Task RecoverActivityAsync(string provider, string connection, JobResource resource,
        OwnerProcess worker, Admission a, bool kill, CancellationToken token)
    {
        var definition = Definition();
        var entries = 0;
        var replacement = new ProtectedStep(_ => Task.CompletedTask, () => Interlocked.Increment(ref entries));
        await using var host = await HostAsync(provider, connection, replacement, definition, token);
        var store = host.GetRequiredService<IWorkflowEventStore>();
        var id = InstanceId.Parse(a.Instance.ToString());
        var target = await host.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference)
            .GetInstanceAsync(id, token);
        var held = Assert.Single((await CheckpointAsync(host, id, token)).RuntimeState.ActiveResourceTickets);
        Assert.Equal(WorkflowCancellationRequestStatus.Requested, await target.RequestCancellationAsync(token));
        Assert.Equal(WorkflowInstanceStatus.CancellationRequested, (await target.GetSnapshotAsync(token)).Status);
        Assert.False(await PhysicalActivityProbe.HasReturnedAsync(store, a.Instance, a.Operation, a.Attempt, token));

        if (kill)
        {
            // No more heartbeats, no further user request and no synthetic
            // provider time. Recovery must discover the stream by itself.
            await worker.KillAndJoinAsync();
        }
        else
        {
            // The original process is still gated in application code. Advance
            // only the replacement store clock beyond the last activity window.
            InstanceOwnerTests.AdvanceClaimClock(store, TimeSpan.FromMinutes(1));
        }

        var pump = host.GetServices<IHostedService>().OfType<OrcaCoreContinuationPumpHostedService>().Single();
        await pump.StartAsync(token);
        try
        {
            while ((await target.GetSnapshotAsync(token)).Status == WorkflowInstanceStatus.CancellationRequested)
                await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, token);
        }
        finally { await pump.StopAsync(CancellationToken.None); }

        Assert.Equal(WorkflowInstanceStatus.Cancelled, (await target.GetSnapshotAsync(token)).Status);
        Assert.False(await PhysicalActivityProbe.HasReturnedAsync(store, a.Instance, a.Operation, a.Attempt, token));
        var events = await JournalAsync(host, id, token);
        Assert.Single(events.OfType<WorkflowTerminalEvent>());
        Assert.DoesNotContain(events.OfType<WorkflowStepCompletedEvent>(), e => e.StepPath == "root/1/lease/0");
        if (!kill)
        {
            await resource.FenceAsync(a.Lease, token);
            await worker.ReturnStepAsync(token);
            await worker.ResumeAndJoinAsync(a, token);
            AssertJob(a, Assert.Single(await resource.ReadAsync(token)), accepted: false, active: false);
            Assert.True(await PhysicalActivityProbe.HasReturnedAsync(store, a.Instance, a.Operation, a.Attempt, token,
                replayReceipt: true));
            Assert.Equal(events.Select(e => e.EventId), (await JournalAsync(host, id, token)).Select(e => e.EventId));
        }
        else Assert.Empty(await resource.ReadAsync(token));

        var pools = host.GetRequiredService<IResourcePoolStore>();
        var pool = (await pools.GetPoolAsync(Pool.Value, token)).Value;
        Assert.Equal(held, Assert.Single(pool.HeldTickets));
        Assert.Equal(0, pool.AvailableCapacity);
        Assert.False((await pools.GetReleaseEvidenceAsync(LeaseProtectionToken.Parse(a.Lease), token)).HasValue);
        Assert.Equal(0, Volatile.Read(ref entries));
    }
}
