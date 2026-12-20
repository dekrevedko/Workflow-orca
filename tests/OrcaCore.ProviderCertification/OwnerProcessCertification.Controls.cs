using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class OwnerProcessCertification
{
    private static async Task ControlAsync(Host host, Worker worker, Scenario p, InstanceId id, CancellationToken token)
    {
        if (p.Cut == Cut.Paused) await worker.SuspendAsync(true, token);
        var died = p.Cut is Cut.Killed or Cut.BeforeControlAppend or Cut.AfterControlAppend;
        if (died) await worker.KillAsync();
        var original = await host.ReadAsync(id, token);
        var first = Assert.Single(original.Activity.Values);
        Assert.Null(first.Returned);
        Assert.Null(first.Dispatch.Deadline);
        Assert.Null(original.WorkflowDeadline);
        if (p.Cut is Cut.BeforeControlAppend or Cut.AfterControlAppend)
        {
            Assert.Equal(InstanceControl.Cancellation, original.Control);
            Assert.Equal(p.Cut == Cut.BeforeControlAppend, original.AcknowledgeBy.HasValue);
            Assert.Equal(p.Cut == Cut.AfterControlAppend,
                (await host.HistoryAsync(id, token)).Any(e => e is WorkflowCancellationRequestedEvent));
            if (p.Cut == Cut.BeforeControlAppend)
            {
                // Stalled control registration must be taken over at the shorter
                // acknowledgement boundary, while both 30s windows still hold.
                var due = original.AcknowledgeBy!.Value;
                Assert.True(due < first.Until && due < original.Until);
                host.AdvanceTo(due.AddMilliseconds(-1));
                Assert.DoesNotContain(id.Value, await host.Authority.DiscoverExpiredAsync(10, token));
                host.AdvanceTo(due);
                Assert.Contains(id.Value, await host.Authority.DiscoverExpiredAsync(10, token));
                await host.Runtime.DriveAsync(id, DurableDriveMode.RequiredShared, token);
                var acknowledged = await host.ReadAsync(id, token);
                Assert.True(acknowledged.Epoch > original.Epoch);
                Assert.Null(acknowledged.AcknowledgeBy);
                Assert.False(acknowledged.Terminal);
                Assert.Single((await host.HistoryAsync(id, token)).OfType<WorkflowCancellationRequestedEvent>());
            }
        }
        else if (p.Cut == Cut.Forced)
        {
            var terminate = new TerminateWorkflowCommand
            {
                CommandId = CommandId.New(), InstanceId = id, RequestedAt = await host.Authority.UtcNowAsync(token)
            };
            Assert.Equal(DurableCommandOutcome.Committed, (await host.Processor.ProcessAsync(terminate, token)).Outcome);
            Assert.True((await host.ReadAsync(id, token)).Terminal);
            Assert.Null(Assert.Single((await host.ReadAsync(id, token)).Activity.Values).Returned);
        }
        else
        {
            await host.CancelAsync(id, token);
            var pending = await host.ReadAsync(id, token);
            Assert.True(pending.Epoch > first.Dispatch.Grant.Epoch);
            Assert.Equal(InstanceControl.Cancellation, pending.Control);
            Assert.False(pending.Terminal);
            Assert.Null(pending.AcknowledgeBy);
            Assert.Equal(WorkflowInstanceStatus.CancellationRequested, (await host.Events.LoadCheckpointAsync(id, token)).Value.Status);
        }

        if (died || p.Cut == Cut.Paused)
        {
            Assert.False(File.Exists(p.FileName("signal")));
            host.AdvanceTo((await host.Authority.UtcNowAsync(token)).AddMinutes(1));
            await DiscoverAsync(host, id, token);
            Assert.Null(Assert.Single((await host.ReadAsync(id, token)).Activity.Values).Returned);
            Assert.Single((await host.HistoryAsync(id, token)).OfType<WorkflowCancellationRequestedEvent>());
            if (died) return;
            await worker.SuspendAsync(false, token);
        }

        await worker.ExpectAsync("signal", token);
        Assert.Equal(worker.Id, Read<Submission>(p.FileName("signal")).Pid);
        if (p.Cut == Cut.LiveRollback)
        {
            Assert.True(Assert.Single((await host.ReadAsync(id, token)).Activity.Values).Until > first.Until);
            await host.Runtime.DriveAsync(id, DurableDriveMode.RequiredShared, token);
            Assert.False((await host.ReadAsync(id, token)).Terminal);
        }
        else Assert.True((await host.ReadAsync(id, token)).Terminal);
        var held = (await host.Pools.GetPoolAsync("X", token)).Value.HeldTickets;
        if (p.Cut == Cut.Forced)
        {
            await worker.ExpectAsync("draining", token);
            Assert.Single(held);
            var checkpoint = (await host.Events.LoadCheckpointAsync(id, token)).Value;
            var lease = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).OwnedObligations);
            Assert.Equal("Quarantined", lease.LeasePhase);
        }
        Write(p.FileName("resume"), true);
        Write(p.FileName("return"), true);
        if (p.Cut == Cut.LiveRollback)
        {
            await worker.ExpectAsync("retried", token);
            Assert.Equal(id.Value, Read<Guid>(p.FileName("lost")));
            Assert.Equal(id.Value, Read<Guid>(p.FileName("retried")));
            await DiscoverAsync(host, id, token);
        }
        var settled = await host.ReadAsync(id, token);
        while (Assert.Single(settled.Activity.Values).Returned is null)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, token);
            settled = await host.ReadAsync(id, token);
        }
        var terminal = (await host.Events.LoadCheckpointAsync(id, token)).Value;
        Write(p.FileName("duplicate"), true);
        await worker.ExpectPassAsync(token);
        Assert.Equal(terminal.StreamVersion, (await host.Events.LoadCheckpointAsync(id, token)).Value.StreamVersion);
        Assert.Equal(Assert.Single(settled.Activity.Values), Assert.Single((await host.ReadAsync(id, token)).Activity.Values));
        Assert.Equal(held, (await host.Pools.GetPoolAsync("X", token)).Value.HeldTickets);
    }
}
