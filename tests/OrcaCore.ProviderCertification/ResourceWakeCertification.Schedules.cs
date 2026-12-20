using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Internal;
using OrcaCore.Durable.Hosting;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceWakeCertification
{
    private static async Task ColdMatchAsync(Fixture f)
    {
        await f.PromoteAsync(); f.Clock.Now = f.Deadline.AddSeconds(-1);
        var port = new Port(f) { Inner = f.EventStore };
        var sender = f.Actor(port, ingressOnly: true);
        var ingress = sender.GetRequiredService<IWorkflowEventIngress>();
        var activeW = await f.VersionAsync(); var activeG = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
        var wrong = f.Event("wrong", correlation: true, key: "wrong-holder");
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(wrong, f.Ct));
        Assert.Equal(InboxRecordState.Received, (await f.InboxStore.GetByEventIdAsync(wrong.EventId, f.Ct)).Value.State);
        Assert.Equal(f.Wait, Assert.Single((await f.CheckpointAsync()).RuntimeState.ActiveWaits));
        Assert.Empty((await f.CheckpointAsync()).RuntimeState.PendingResumes);
        Assert.Equal(activeW, await f.VersionAsync()); Assert.Equal(activeG, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        var e1 = f.Event("E1");
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(e1, f.Ct));
        var batch = Assert.Single(port.Returned, row => row.Result.IsSuccess && row.Batch.Events.OfType<WorkflowWaitMatchedEvent>().Any()).Batch;
        await f.AssertPendingAsync(e1, batch);
        var pendingW = await f.VersionAsync(); var pendingG = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(e1, f.Ct));
        Assert.IsType<WorkflowEventAcceptanceRejection.EventConflict>(Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(await ingress.AcceptAsync(f.Event("E1", key: "different-fingerprint"), f.Ct)).Reason);
        Assert.Equal(pendingW, await f.VersionAsync());
        Assert.Equal(pendingG.Version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        await f.ObserveAsync("matched-before-owning-pump"); await sender.DisposeAsync();
        var outbox = new OutboxProbe(f.OutboxStore); var owner = new Port(f) { Inner = f.EventStore };
        var pump = f.PumpAsync(outbox, owner); f.Tasks.Add(pump);
        await AwaitBodyAsync(f, pump); await AssertOwnedBodyAsync(f, outbox, owner, batch, e1, priorConsumes: 0);
        var atEntryW = await f.VersionAsync(); var atEntryG = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
        var late = new Port(f) { Inner = f.EventStore }; var lateSender = f.Actor(late, ingressOnly: true);
        var lateIngress = lateSender.GetRequiredService<IWorkflowEventIngress>();
        var e2 = f.Event("E2", correlation: true);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await lateIngress.AcceptAsync(e2, f.Ct));
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await lateIngress.AcceptAsync(e1, f.Ct));
        Assert.Equal(InboxRecordState.Received, (await f.InboxStore.GetByEventIdAsync(e2.EventId, f.Ct)).Value.State);
        Assert.Equal(atEntryW, await f.VersionAsync());
        Assert.Equal(atEntryG, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.DoesNotContain(late.Returned, row => row.Result.IsSuccess);
        await FinishBodyAsync(f, outbox, pump, batch);
    }

    private static async Task AwaitBodyAsync(Fixture f, Task pump)
    {
        if (await Task.WhenAny(f.Body.Entered.Task, pump).WaitAsync(f.Ct) == pump && !f.Body.Entered.Task.IsCompleted)
        { await pump; Assert.Fail("R04.ColdPumpEntersOriginalBody: the winning durable continuation must drive the protected occurrence"); }
        await f.Body.Entered.Task.WaitAsync(f.Ct);
    }

    private static async Task AssertOwnedBodyAsync(Fixture f, OutboxProbe outbox, Port owner, ProviderCommitBatch match,
        WorkflowInboundEvent inbound, int priorConsumes)
    {
        var target = Assert.Single(match.OutboxRecords, row => row.Kind == OutboxKinds.Continue);
        var claimed = Assert.Single(outbox.Claims);
        Assert.True(claimed.OutboxRecordId.Equals(target.OutboxRecordId) && claimed.DispatchAttempt > 0,
            "R04.ExactMatchSignalClaim: only the actual match-generated signal can cause this cold drive");
        var history = await f.HistoryAsync();
        var acquired = Assert.Single(history.OfType<WorkflowResourcePoolAcquiredEvent>());
        Assert.Equal(f.Original, acquired.Tickets.OrderBy(ticket => ticket.PoolName));
        var consumed = history.OfType<WorkflowResumeConsumedEvent>().ToArray(); Assert.Equal(priorConsumes + 1, consumed.Length);
        Assert.True(consumed[^1].CommandId.Equals(acquired.CommandId) && consumed[^1].WaitId.Equals(f.Wait.WaitId),
            "R04.ExactResumeConsumed: the E2/E1 pending occurrence is consumed with its one acquisition");
        Assert.Equal(f.Wait.FiberId, consumed[^1].FiberId); Assert.Equal(f.Wait.ScopeId, consumed[^1].ScopeId);
        Assert.Equal(inbound.EventId, history.OfType<WorkflowWaitMatchedEvent>().Last().MatchedEventId);
        Assert.True(history.ToList().IndexOf(consumed[^1]) < history.ToList().IndexOf(acquired));
        Assert.Empty((await f.CheckpointAsync()).RuntimeState.PendingResumes); Assert.Empty((await f.CheckpointAsync()).RuntimeState.ActiveWaits);
        Assert.Single(owner.Returned, row => row.Result.IsSuccess && row.Batch.Checkpoint?.LastStepPath?.EndsWith(":attempt-admission", StringComparison.Ordinal) == true);
        Assert.Equal(1, f.Body.Calls); Assert.Equal(1, f.Attempt); Assert.False(string.IsNullOrEmpty(f.Operation));
        var b4 = f.Facts.Rows.First(row => row.Barrier == DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed);
        var activation = Assert.Single(owner.CommittedCuts, cut => cut.W == b4.WorkflowVersion);
        var held = DurableExecutionEnvelopeV2.Deserialize(activation.Batch.Checkpoint!.Payload);
        Assert.Equal("Held", AssertOccurrence(f, held).LeasePhase);
        Assert.Equal(f.Original, activation.Batch.Checkpoint.RuntimeState.ActiveResourceTickets.OrderBy(ticket => ticket.PoolName));
        Assert.Equal(activation.G + 1, b4.GovernanceVersion);
        await f.ObserveAsync("cold-body-gated");
    }

    private static async Task FinishBodyAsync(Fixture f, OutboxProbe outbox, Task<int> pump, ProviderCommitBatch match)
    {
        f.Body.Return.TrySetResult(); Assert.Equal(1, await pump);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await f.CheckpointAsync()).Status);
        var history = await f.HistoryAsync(); var acquired = Assert.Single(history.OfType<WorkflowResourcePoolAcquiredEvent>());
        Assert.Equal(acquired.Tickets, Assert.Single(history.OfType<WorkflowResourcePoolReleasedEvent>()).Tickets);
        Assert.Empty(await f.TicketsAsync()); Assert.Equal(1, f.Body.Calls);
        await AssertSignalAckAsync(f, outbox, match);
        await f.ObserveAsync("completed-and-match-signal-acknowledged");
    }

    private static async Task MatchBeforeDeadlineAsync(Fixture f)
    {
        await f.PromoteAsync(); f.Clock.Now = f.Deadline.AddSeconds(-1);
        var port = new Port(f) { Inner = f.EventStore }; var sender = f.Actor(port, ingressOnly: true);
        var e1 = f.Event("E1"); Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await sender.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(e1, f.Ct));
        var match = Assert.Single(port.Returned, row => row.Result.IsSuccess && row.Batch.Events.OfType<WorkflowWaitMatchedEvent>().Any()).Batch;
        await f.AssertPendingAsync(e1, match); await f.ObserveAsync("predeadline-matched-without-acquisition"); await sender.DisposeAsync();
        f.Clock.Now = f.Deadline;
        var outbox = new OutboxProbe(f.OutboxStore); var owner = new Port(f) { Inner = f.EventStore };
        var pump = f.PumpAsync(outbox, owner); f.Tasks.Add(pump); Assert.Equal(1, await pump);
        await AssertSignalAckAsync(f, outbox, match);
        Assert.Equal(InboxRecordState.Applied, (await f.InboxStore.GetByEventIdAsync(e1.EventId, f.Ct)).Value.State);
        await AssertTimedOutAsync(f, owner);
    }

    private static async Task DeadlineFirstAsync(Fixture f, Type? providerType)
    {
        await f.PromoteAsync(); f.Clock.Now = f.Deadline.AddSeconds(-1);
        var ready = new TaskCompletionSource<ProviderCommitBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); f.Finally.Add(() => release.TrySetResult());
        var stopped = f.Cancellation(); var port = new Port(f) { Inner = f.EventStore };
        port.BeforeNative = async (batch, ct) => { if (batch.Events.OfType<WorkflowWaitMatchedEvent>().Any() && ready.TrySetResult(batch)) await release.Task.WaitAsync(ct); };
        port.AfterNative = (batch, result) => { if (ready.Task.IsCompletedSuccessfully && ReferenceEquals(batch, ready.Task.Result) && result.IsFailure) { stopped.Cancel(); throw new OperationCanceledException(stopped.Token); } };
        var sender = f.Actor(port, ingressOnly: true); var e1 = f.Event("E1");
        var accept = sender.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(e1, stopped.Token).AsTask(); f.Tasks.Add(accept);
        var prepared = await AwaitPreparedAsync(ready.Task, accept, f.Ct);
        var operation = Assert.Single(prepared.InboxOperations);
        Assert.Equal(e1.EventId, operation.EventId); Assert.Equal(InboxRecordState.Received, operation.ExpectedState);
        Assert.Equal(InboxRecordState.Applied, operation.State); Assert.Equal(f.Instance, operation.TargetInstanceId);
        var beforeRoutes = (await f.MatchSnapshotAsync()).RouteRevisions;
        Assert.Equal(prepared.InboxRouteMutations.Select(row => (row.Route, row.ExpectedRevision)), beforeRoutes.Select(row => (row.Route, row.Revision)));
        var received = (await f.InboxStore.GetByEventIdAsync(e1.EventId, f.Ct)).Value;
        Assert.Equal(InboxRecordState.Received, received.State);
        Assert.Equal(InboxRouteKinds.Direct, received.Route!.Kind);
        Assert.Equal(received.Revision, operation.ExpectedDeliveryRevision);
        Assert.Equal(received.Generation, operation.Generation);
        Assert.Equal(prepared.ExpectedVersion, await f.VersionAsync());
        f.Clock.Now = f.Deadline;
        await InstanceOwnerTests.ExpireOwnerAsync(f.EventStore, f.Instance, f.Ct);
        var owner = new Port(f) { Inner = f.EventStore }; await f.Runtime(f.Actor(owner), owner).DriveAsync(f.Instance, f.Ct);
        var terminal = await f.CheckpointAsync(); var terminalW = await f.VersionAsync(); var terminalG = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        Assert.Equal(WorkflowInstanceStatus.TimedOut, terminal.Status);
        Assert.Equal(WorkflowInstanceStatus.TimedOut, Assert.Single((await f.HistoryAsync()).OfType<WorkflowTerminalEvent>()).Status);
        Assert.True(terminalW.Value > prepared.ExpectedVersion.Value);
        var poisoned = (await f.InboxStore.GetByEventIdAsync(e1.EventId, f.Ct)).Value;
        Assert.True(poisoned.State == InboxRecordState.Poisoned && poisoned.PoisonCode == DurableInboxPoisonCodes.TargetTerminal,
            "R04.TerminalInboxDisposition: the accepted Direct event must be retired by terminal ownership");
        Assert.Equal(e1.EventId, poisoned.EventId); Assert.Equal(f.Instance, poisoned.InstanceId);
        Assert.Equal(DurableInboundEventNormalizer.Normalize(e1).Fingerprint, poisoned.EnvelopeFingerprint);
        var afterRoutes = (await f.MatchSnapshotAsync()).RouteRevisions;
        Assert.Equal(received.Revision + 1, poisoned.Revision);
        Assert.Equal(received.Generation, poisoned.Generation);
        Assert.Equal(received.Route, poisoned.Route);
        Assert.Equal(beforeRoutes.Select(r => r.Route == received.Route ? r with { Revision = r.Revision + 1 } : r),
            afterRoutes);
        await f.ObserveAsync("deadline-won-before-stale-match"); release.TrySetResult();
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await accept);
        var rejected = Assert.Single(port.Returned).Result; Assert.True(rejected.IsFailure);
        var expected = providerType?.Name.StartsWith("PostgreSql", StringComparison.Ordinal) == true
            ? EventStoreConflict.ExpectedVersionMismatch(prepared.ExpectedVersion, terminalW)
            : EventStoreConflict.InboxRouteChanged(prepared.InboxRouteMutations.First().Route);
        Assert.True(stopped.IsCancellationRequested);
        // The blocked append has its original owner, route and stream fences.
        // SQL Server validates ownership before opening the document. The other
        // providers see the stale Direct route before they check the owner.
        var blocked = providerType?.Name.StartsWith("SqlServer", StringComparison.Ordinal) == true
            ? InstanceAuthority.Conflict() : EventStoreConflict.InboxRouteChanged(received.Route);
        Assert.Equal(blocked.Error.Message, rejected.Error.Message);
        await AssertExpiredGrantAsync(f, prepared, terminalW);

        // Isolate stale stream version versus lost Received state in a separate
        // probe. Refresh only the revision checks that now also fence poison.
        var currentRevisions = prepared with
        {
            InboxRouteMutations = afterRoutes.Select(r => new InboxRouteMutation(r.Route, r.Revision)).ToArray(),
            InboxOperations = [operation with { ExpectedDeliveryRevision = poisoned.Revision }]
        };
        var replay = await InstanceOwnerTests.AppendFixtureAsync(f.EventStore, currentRevisions, f.Ct);
        Assert.True(replay.IsFailure);
        Assert.Equal(expected.Error.Message, replay.Error.Message);
        var versionOnly = await InstanceOwnerTests.AppendFixtureAsync(f.EventStore, new ProviderCommitBatch
        {
            StreamId = prepared.StreamId, ExpectedVersion = prepared.ExpectedVersion
        }, f.Ct);
        Assert.True(versionOnly.IsFailure);
        Assert.Equal(EventStoreConflict.ExpectedVersionMismatch(prepared.ExpectedVersion, terminalW).Error.Message, versionOnly.Error.Message);
        var inboxOnly = await InstanceOwnerTests.AppendFixtureAsync(f.EventStore, new ProviderCommitBatch
        {
            StreamId = prepared.StreamId, ExpectedVersion = terminalW, InboxOperations = currentRevisions.InboxOperations,
            InboxRouteMutations = currentRevisions.InboxRouteMutations
        }, f.Ct);
        Assert.True(inboxOnly.IsFailure);
        Assert.Equal(EventStoreConflict.InboxRouteChanged(prepared.InboxRouteMutations.First().Route).Error.Message, inboxOnly.Error.Message);
        Assert.Equal(terminalW, await f.VersionAsync());
        Assert.Equal(terminalG.Version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.Equal(poisoned, (await f.InboxStore.GetByEventIdAsync(e1.EventId, f.Ct)).Value);
        foreach (var signal in prepared.OutboxRecords) Assert.False((await f.OutboxStore.GetStateAsync(signal.OutboxRecordId, f.Ct)).HasValue);
        Assert.Empty((await f.HistoryAsync()).OfType<WorkflowWaitMatchedEvent>());
        await AssertTimedOutAsync(f, owner);
    }

    private static async Task<ProviderCommitBatch> AwaitPreparedAsync(Task<ProviderCommitBatch> ready, Task caller, CancellationToken ct)
    {
        if (await Task.WhenAny(ready, caller).WaitAsync(ct) == caller && !ready.IsCompleted)
        { await caller; Assert.Fail("R04.ActualPreparedAppend: the real caller must reach its provider boundary"); }
        return await ready.WaitAsync(ct);
    }

    private static async Task AssertTimedOutAsync(Fixture f, Port owner)
    {
        var checkpoint = await f.CheckpointAsync(); Assert.Equal(WorkflowInstanceStatus.TimedOut, checkpoint.Status);
        var terminal = Assert.Single((await f.HistoryAsync()).OfType<WorkflowTerminalEvent>()); Assert.Equal(WorkflowInstanceStatus.TimedOut, terminal.Status);
        Assert.Equal(0, f.Body.Calls); Assert.Empty((await f.HistoryAsync()).OfType<WorkflowResourcePoolAcquiredEvent>());
        Assert.DoesNotContain(f.Facts.Rows, row => row.Barrier == DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed);
        Assert.DoesNotContain(owner.Returned, row => row.Result.IsSuccess && row.Batch.Checkpoint?.LastStepPath?.EndsWith(":attempt-admission", StringComparison.Ordinal) == true);
        var receipt = await f.Pools.GetReleaseEvidenceAsync(LeaseProtectionToken.Parse(f.Lease.ProtectionToken!), f.Ct);
        Assert.True(receipt.HasValue && receipt.Value.ReleasedTickets.Count == 2,
            "R04.DeadlineReleasesPromotedTickets: timeout must compensate the complete promoted occurrence");
        Assert.Equal(f.Original, receipt.Value.ReleasedTickets.OrderBy(ticket => ticket.PoolName)); Assert.Empty(await f.TicketsAsync());
        var releasedEvent = Assert.Single((await f.HistoryAsync()).OfType<WorkflowResourcePoolReleasedEvent>());
        Assert.Equal(f.Instance, releasedEvent.InstanceId); Assert.Equal(f.Lease.HolderKey, releasedEvent.HolderKey);
        Assert.Equal(f.Wait.FiberId, releasedEvent.FiberId); Assert.Equal(f.Wait.ScopeId, releasedEvent.ScopeId);
        Assert.Equal(f.Original, releasedEvent.Tickets.OrderBy(ticket => ticket.PoolName));
        Assert.Equal("Released", AssertOccurrence(f, DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload)).LeasePhase);
        var terminalCut = Assert.Single(owner.CommittedCuts, cut => cut.Batch.Events.OfType<WorkflowTerminalEvent>().Any());
        var compensatedCut = Assert.Single(owner.CommittedCuts, cut => cut.Batch.Events.OfType<WorkflowResourcePoolReleasedEvent>().Any());
        var gap = Assert.Single(owner.BeforeCompensations);
        Assert.Same(compensatedCut.Batch, gap.Batch); Assert.Equal(terminalCut.W, gap.W);
        Assert.Equal(compensatedCut.G, gap.G); Assert.True(gap.G > terminalCut.G);
        Assert.True(compensatedCut.W > terminalCut.W && compensatedCut.G > terminalCut.G,
            "R04.TerminalThenCompensation: terminal W precedes actual G release and compensated W");
        using (var retained = JsonDocument.Parse(terminalCut.Governance))
        using (var released = JsonDocument.Parse(compensatedCut.Governance))
        {
            var heldIds = retained.RootElement.GetProperty("State").GetProperty("Tickets").EnumerateArray()
                .Select(ticket => ticket.GetProperty("TicketId").GetString()).ToArray();
            Assert.Equal(f.Original.Select(ticket => ticket.TicketId.ToString("N")), heldIds);
            Assert.Empty(released.RootElement.GetProperty("State").GetProperty("Tickets").EnumerateArray());
        }
        var before = await f.Governance.LoadLatestAsync(f.Partition, f.Ct); var beforeW = await f.VersionAsync();
        await f.Runtime(f.Actor()).DriveAsync(f.Instance, f.Ct);
        Assert.Equal(before.Version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.Equal(beforeW, await f.VersionAsync());
        Assert.Equal(JsonSerializer.Serialize(releasedEvent), JsonSerializer.Serialize(Assert.Single((await f.HistoryAsync()).OfType<WorkflowResourcePoolReleasedEvent>())));
        Assert.Equal("Released", AssertOccurrence(f, DurableExecutionEnvelopeV2.Deserialize((await f.CheckpointAsync()).Payload)).LeasePhase);
        var ingress = f.Actor(ingressOnly: true).GetRequiredService<IWorkflowEventIngress>(); var late = f.Event("after-terminal");
        var rejected = Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(await ingress.AcceptAsync(late, f.Ct));
        Assert.IsType<WorkflowEventAcceptanceRejection.DirectInstanceTerminal>(rejected.Reason);
        Assert.False((await f.InboxStore.GetByEventIdAsync(late.EventId, f.Ct)).HasValue);
        var borrower = f.Blocker with { HolderKey = "successor" };
        var next = await f.Pools.AcquireAsync(borrower, f.Ct); Assert.Equal(ResourcePoolAcquireStatus.Granted, next.Status);
        Assert.Equal(new[] { "X", "Y" }, next.Tickets.OrderBy(ticket => ticket.PoolName).Select(ticket => ticket.PoolName));
        Assert.Equal(new[] { 1, 2 }, next.Tickets.OrderBy(ticket => ticket.PoolName).Select(ticket => ticket.Count));
        foreach (var ticket in next.Tickets)
        {
            Assert.Equal(borrower.HolderInstanceId, ticket.HolderInstanceId); Assert.Equal(borrower.HolderKey, ticket.HolderKey);
            Assert.DoesNotContain(f.Original, original => original.TicketId == ticket.TicketId);
        }
        Assert.Equal(f.Original.Select(ticket => ticket.ProviderGeneration + 1), next.Tickets.OrderBy(ticket => ticket.PoolName).Select(ticket => ticket.ProviderGeneration));
        await f.Pools.ReleaseAsync(new(borrower.HolderInstanceId, borrower.HolderKey, f.Clock.Now), f.Ct);
        await f.ObserveAsync("deadline-settled-and-successor-qualified");
    }

    private static DurableOwnedObligationState AssertOccurrence(Fixture f, DurableExecutionEnvelopeV2 envelope)
    {
        Assert.Equal(f.InitialEnvelope.ContinueAsNewGeneration, envelope.ContinueAsNewGeneration);
        var lease = Assert.Single(envelope.OwnedObligations, row => row.Kind == DurableOwnedObligationKind.Resource);
        Assert.Equal(f.Lease.ObligationId, lease.ObligationId); Assert.Equal(f.Lease.FiberId, lease.FiberId); Assert.Equal(f.Lease.ScopeId, lease.ScopeId);
        Assert.Equal(f.Lease.HolderKey, lease.HolderKey); Assert.Equal(f.Lease.ProtectionToken, lease.ProtectionToken);
        Assert.Equal(f.Lease.RegistrationSequence, lease.RegistrationSequence); Assert.Equal(f.Lease.LeaseRequirements, lease.LeaseRequirements);
        Assert.Equal(f.Lease.InstructionId, lease.InstructionId); Assert.Equal(f.Lease.AuthoredPath, lease.AuthoredPath);
        return lease;
    }

    private static async Task AssertSignalAckAsync(Fixture f, OutboxProbe outbox, ProviderCommitBatch match)
    {
        var target = Assert.Single(match.OutboxRecords, row => row.Kind == OutboxKinds.Continue).OutboxRecordId;
        var claimed = Assert.Single(outbox.Claims); Assert.Equal(target, claimed.OutboxRecordId); Assert.True(claimed.DispatchAttempt > 0);
        var mark = Assert.Single(outbox.Marks); Assert.Equal(target, mark.Id); Assert.Equal(claimed.DispatchAttempt, mark.Attempt);
        Assert.True(mark.Applied); Assert.Equal(OutboxRecordState.Dispatched, mark.State);
        Assert.Equal(OutboxRecordState.Dispatched, (await f.OutboxStore.GetStateAsync(target, f.Ct)).Value);
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "exact-match-signal-acknowledged",
            id = target.ToString(), attempt = claimed.DispatchAttempt, state = mark.State.ToString(), applied = mark.Applied }));
    }
}
