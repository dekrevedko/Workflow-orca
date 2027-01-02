using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Hosting.Tests;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DurableResourceGrantRaceCertification
{
    public enum LiveCase { DrainLedger77, CancelBody90, LostLedger98, CancelWait105And127, FailPair128, MatchPayment129, QueuedDeadline133, ChildExpiry }
    public sealed class LiveSchedules : TheoryData<LiveCase>
    {
        public LiveSchedules()
        {
            foreach (var scenario in Enum.GetValues<LiveCase>()) Add(scenario);
        }
    }

    public static async Task LiveOwnershipAsync(Func<IServiceCollection> services, Type? providerType, LiveCase scenario)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = guard.Token;
        var partition = ResourceGovernancePartitionId.Create($"live-{Guid.CreateVersion7():N}");
        var x = ResourcePoolName.Create("X");
        var y = ResourcePoolName.Create("Y");
        var clock = new QueueClock();
        var step = new LiveLedger(ct);
        var queued = scenario == LiveCase.QueuedDeadline133;
        var rejected = scenario == LiveCase.FailPair128;
        var child = scenario == LiveCase.ChildExpiry;
        var timeout = child || scenario == LiveCase.LostLedger98;
        var merged = 0;
        CheckpointWrite? failedChild = null;
        var drain = scenario == LiveCase.DrainLedger77;
        var waiting = scenario is LiveCase.CancelWait105And127 or LiveCase.MatchPayment129;
        ServiceProvider Host(IServiceCollection registrations)
        {
            if (rejected) ProtectedEffectProbe.Register(registrations, typeof(LiveLedger), step.LookupAsync);
            return BuildHost(registrations.AddSingleton(step), partition,
                DurableResourcePoolDefinition.Create(x, 1, TimeSpan.FromHours(1)),
                DurableResourcePoolDefinition.Create(y, 1, TimeSpan.FromHours(2)));
        }
        await using var backing = Host(services());
        if (providerType is not null)
            await backing.GetServices<IHostedService>().Single(s => s.GetType().Assembly == providerType.Assembly).StartAsync(ct);
        var native = backing.GetRequiredService<IDurableResourceGovernanceStore>();
        var probe = new AdmissionStoreProbe(native);
        await using var submitter = Host(services().AddSingleton<IDurableResourceGovernanceStore>(probe));
        await using var peer = Host(services().AddSingleton<IDurableResourceGovernanceStore>(probe));
        foreach (var host in new[] { backing, submitter, peer })
            EventStoreCertificationTests.SetClaimClock(host.GetRequiredService<IWorkflowOutboxStore>(), clock.GetUtcNow);
        var events = peer.GetRequiredService<IWorkflowEventStore>();
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(events);
        var pools = peer.GetRequiredService<IResourcePoolStore>();
        var peerDefinitions = new DurableDefinitionRegistry(peer);
        var childProbe = new DagEventStoreProbe
        {
            Inner = events,
            AfterAppend = batch =>
            {
                if (failedChild is not null || batch.Checkpoint is not { ContentType: DurableExecutionEnvelopeV2.ContentType } checkpoint) return;
                var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
                if (envelope.Fibers.Any(f => f.Phase == DurableFiberPhase.Failed))
                    failedChild = checkpoint;
            }
        };
        var processor = child ? new DurableCommandProcessor(childProbe, pools)
            { DeadlineClock = TimeProvider.System, Definitions = peerDefinitions } : peer.GetRequiredService<DurableCommandProcessor>();
        var blocker = InstanceId.Parse(Guid.CreateVersion7().ToString());
        if (queued)
            Assert.Single((await pools.AcquireAsync(new(blocker, "block", [new("X", 1)], clock.Now, null), ct)).Tickets);
        var request = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(x), ResourceLeaseRequirement.Require(y));
        var root = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i);
        var correlation = CorrelationId.Create($"invoice-{partition}");
        var payment = WorkflowEventContract.Create(EventName.Create("payment"), new EventContractVersion(2));
        var flow = child ? root.Parallel<string>(branches => branches
                .Branch<int>(AuthoredBranchId.Create("posting"), _ => 1,
                    branch => branch.AcquireResources(request, body =>
                        body.Then<LiveLedger>().WithStepTimeout(TimeSpan.FromSeconds(12)).Return(_ => "unreachable")))
                .Branch<int>(AuthoredBranchId.Create("sibling"), _ => 2, branch => branch.Return(_ => "ok")))
            .WhenAllOutcomes((_, outcomes) =>
            {
                // The parent can observe the child failure only after the same
                // native checkpoint detached its exact protected obligation.
                Assert.NotNull(failedChild);
                var cut = DurableExecutionEnvelopeV2.Deserialize(failedChild.Payload);
                var held = Assert.Single(cut.OwnedObligations, o => o.ProtectionToken is not null);
                Assert.Equal("Quarantined", held.LeasePhase);
                Assert.Equal(DurableFiberPhase.Failed, Assert.Single(cut.Fibers, f => f.FiberId == held.FiberId).Phase);
                Assert.Equal("WF-STEP-TIMEOUT", Assert.IsType<BranchOutcome<string>.Failed>(outcomes[0]).Failure.Code);
                Assert.Equal("ok", Assert.IsType<BranchOutcome<string>.Succeeded>(outcomes[1]).Result);
                return Interlocked.Increment(ref merged);
            }).End().Build() : waiting
            ? root.AcquireResources(request, body => body.Wait(payment, _ => correlation, TimeSpan.FromMinutes(10))).End().Build()
            : timeout
                ? root.AcquireResources(request, body => body.Then<LiveLedger>().WithStepTimeout(TimeSpan.FromSeconds(12))).End().Build()
                : (queued ? root.CompleteWithin(TimeSpan.FromMinutes(2)) : root)
                    .AcquireResources(request, body => body.Then<LiveLedger>()).End().Build();
        var captured = new LiveAppend(queued, ct) { Inner = submitter.GetRequiredService<IWorkflowEventStore>() };
        var definitions = child ? new DurableDefinitionRegistry(submitter)
            : submitter.GetRequiredService<DurableDefinitionRegistry>();
        var submission = new DurableCommandProcessor(
            waiting || queued ? captured : captured.Inner, submitter.GetRequiredService<IResourcePoolStore>())
            { Definitions = definitions, DeadlineClock = TimeProvider.System };
        var starter = new DurableWorkflowRuntime(submission, definitions, TimeProvider.System);
        starter.RegisterDefinition(flow);
        var replacement = child
            ? new DurableWorkflowRuntime(processor, peerDefinitions, TimeProvider.System)
            : peer.GetRequiredService<DurableWorkflowRuntime>();
        var projection = new LiveRead(peer.GetRequiredService<IWorkflowProjectionStore>());
        using var hub = new DurableFacadeNotificationHub();
        IWorkflowDefinitionRegistry registry = new DurableWorkflowDefinitionRegistry(replacement, projection, events, processor,
            hub, TimeProvider.System, [x, y]);
        registry.Register(flow);
        Task paused = waiting || queued ? captured.Held.Task : step.Entered.Task;
        var running = StartToCutAsync();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (await Task.WhenAny(paused, running).WaitAsync(ct) == running) await running;
            Assert.True(paused.IsCompletedSuccessfully, $"No submitter cut for {scenario}");
            var id = await (waiting || queued ? captured.Held.Task : step.Entered.Task);
            var lease = Assert.Single(DurableExecutionEnvelopeV2.Deserialize((await events.LoadCheckpointAsync(id, ct)).Value.Payload)
                .OwnedObligations, o => o.ProtectionToken is not null);
            var token = LeaseProtectionToken.Parse(lease.ProtectionToken!);
            var initial = await TicketsAsync();
            Assert.Equal(queued ? 0 : 2, initial.Length);
            var original = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.Current, ct));
            Assert.False(running.IsCompleted);
            var dispatched = await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.Activity.Values.SingleOrDefault(), ct);
            if (waiting || queued) Assert.Null(dispatched);
            else
            {
                Assert.NotNull(dispatched);
                Assert.Equal(original, dispatched.Dispatch.Grant);
                Assert.True(dispatched.Dispatch.Protected);
                Assert.Null(dispatched.Returned);
            }
            Assert.Null(GovernanceFence.Owner.Value);
            await Assert.ThrowsAsync<InvalidOperationException>(() => pools.ReleaseAsync(new(id, lease.HolderKey!, clock.Now), ct));
            Assert.Equal(initial, await TicketsAsync());
            var successor = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(v => v)
                .AcquireResources(request, body => body.Then<CountedStep>()).End().Build();
            replacement.RegisterDefinition(successor);
            var next = (await replacement.StartOrGetAsync<int, int>($"next-{partition}", successor.DefinitionId,
                successor.DefinitionVersion, 2, ct)).InstanceId;
            var count = peer.GetRequiredService<CountedStep>();
            Assert.Equal(0, count.Calls);
            var diagnostic = peer.GetRequiredService<IDurableResourceLeaseDiagnostics>();
            var recovery = peer.GetRequiredService<IDurableResourceLeaseRecovery>();
            var stop = StopConfirmationId.Create($"trusted-{id}");
            if (scenario == LiveCase.CancelWait105And127)
            {
                var xTicket = initial[0];
                var marked = Assert.Single((await pools.ExpireTicketsAsync(xTicket.ReviewDeadline!.Value, ct)).ExpiredTickets);
                Assert.Equal(xTicket with { ReviewMarked = true }, marked.Ticket);
                initial[0] = marked.Ticket;
                Assert.Equal(initial, await TicketsAsync());
                var all = new List<DurableResourceLeaseObligationSnapshot>();
                await foreach (var row in diagnostic.EnumerateOutstandingAsync(ct)) all.Add(row);
                var listed = Assert.Single(all, row => row.ProtectionToken.Equals(token));
                var direct = Assert.IsType<DurableResourceLeaseObligationSnapshot>(await diagnostic.GetAsync(token, ct));
                foreach (var view in new[] { listed, direct })
                {
                    Assert.Equal(DurableResourceLeaseObligationStatus.ReviewMarked, view.Status);
                    Assert.Equal(2, view.Tickets.Count);
                    Assert.True(Assert.Single(view.Tickets, t => t.Pool.Equals(x)).ReviewMarked);
                    Assert.False(Assert.Single(view.Tickets, t => t.Pool.Equals(y)).ReviewMarked);
                }
                Assert.Equal(ProtectedWorkStopConfirmationStatus.NotConfirmable,
                    await recovery.ConfirmProtectedWorkStoppedAsync(token, stop, ct));
            }

            if (drain || rejected)
            {
                await replacement.DriveAsync(id, ct);
                Assert.Equal(1, step.Calls);
                Assert.Equal(initial, await TicketsAsync());
                probe.BeforeAttempt = async (_, _) =>
                {
                    Assert.Equal(original, GovernanceFence.Owner.Value);
                    Assert.Equal(rejected, await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.PendingFailure, ct));
                    Assert.Equal(initial, await TicketsAsync());
                    Assert.NotEqual(WorkflowInstanceStatus.Failed, (await events.LoadCheckpointAsync(id, ct)).Value.Status);
                };
                probe.AfterAttempt = async result =>
                {
                    Assert.IsType<ResourceGovernanceAppendResult.Committed>(result);
                    released.TrySetResult();
                    await resume.Task.WaitAsync(ct);
                };
                if (rejected) step.RejectBeforePosting();
                else step.Return.TrySetResult(new StepResult.Completed());
                if (await Task.WhenAny(released.Task, running).WaitAsync(ct) == running) await running;
                Assert.True(released.Task.IsCompletedSuccessfully);
                probe.BeforeAttempt = null;
                probe.AfterAttempt = null;
                Assert.NotEqual(WorkflowInstanceStatus.Failed, (await events.LoadCheckpointAsync(id, ct)).Value.Status);
                Assert.Equal(initial, (await pools.GetReleaseEvidenceAsync(token, ct)).Value.ReleasedTickets.OrderBy(t => t.PoolName));
                await Assert.ThrowsAsync<InvalidOperationException>(() => pools.PurgeReleaseEvidenceAsync(id, ct));
            }
            if (queued)
            {
                clock.Now = Assert.IsType<DateTimeOffset>(await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.WorkflowDeadline, ct));
                probe.BeforeAttempt = async (_, cuts) =>
                {
                    Assert.Equal(id.Value, GovernanceFence.Owner.Value?.Instance);
                    Assert.Contains(id, cuts.Keys);
                    Assert.NotEqual(WorkflowInstanceStatus.TimedOut, (await events.LoadCheckpointAsync(id, ct)).Value.Status);
                    Assert.False((await pools.GetReleaseEvidenceAsync(token, ct)).HasValue);
                    foreach (var name in new[] { "X", "Y" })
                        Assert.Equal(new[] { id, next }, (await pools.GetPoolAsync(name, ct)).Value.QueuedWaiters.Select(w => w.HolderInstanceId));
                };
                probe.AfterAttempt = async result =>
                {
                    Assert.IsType<ResourceGovernanceAppendResult.Committed>(result);
                    Assert.NotEqual(WorkflowInstanceStatus.TimedOut, (await events.LoadCheckpointAsync(id, ct)).Value.Status);
                    Assert.Empty((await pools.GetReleaseEvidenceAsync(token, ct)).Value.ReleasedTickets);
                    released.TrySetResult();
                };
            }

            if (scenario is LiveCase.CancelBody90 or LiveCase.CancelWait105And127)
            {
                await processor.ProcessAsync(new CancelWorkflowCommand
                    { InstanceId = id, CommandId = CommandId.New(), RequestedAt = clock.Now }, ct);
            }
            else
            {
                if (!queued) clock.Now = clock.Now.AddMinutes(1);
                if (scenario == LiveCase.MatchPayment129)
                {
                    var item = await registry.GetRequiredHandle(flow.Reference).GetInstanceAsync(id, ct);
                    var before = Assert.Single((await item.GetSnapshotAsync(ct)).ActiveWaits);
                    Assert.Equal(payment.Version, before.EventContract?.Version);
                    Assert.NotNull(before.Deadline);
                    projection.Pause = true;
                    var pending = item.GetSnapshotAsync(ct).AsTask();
                    await projection.Captured.Task.WaitAsync(ct);
                    var result = await replacement.RaiseFacadeEventAsync(id, new DurableEventEnvelope
                    {
                        EventId = EventId.Create("accepted"), EventName = "payment",
                        EventContractVersion = payment.Version.Value, CorrelationId = correlation,
                        OccurredAt = clock.Now, Route = new DurableEventRouteEnvelope { Kind = InboxRouteKinds.Direct, InstanceId = id }
                    }, ct, driveAfterDelivery: false);
                    Assert.Equal(DurableCommandOutcome.Committed, result.Outcome);
                    // The same visit the delivery makes, driven here so that its result is known.
                    var visit = await ProtectedLeaseVisits.DriveAsync(replacement, id, events, ct);
                    Assert.True(visit.Outcome == DurableSegmentOutcome.Terminal, $"Unfinished visit: {visit}");
                    projection.Resume.TrySetResult();
                    var after = await pending;
                    Assert.Empty(after.ActiveWaits);
                    Assert.Equal(WorkflowInstanceStatus.Completed, after.Status);
                }
                else
                {
                    // Recovery, the branch outcome and the merge take several segments.
                    var takeover = timeout ? await ProtectedLeaseVisits.DriveAsync(replacement, id, events, ct)
                        : await replacement.DriveAsync(id, ct);
                    if (child)
                    {
                        Assert.Equal(1, merged);
                        Assert.NotNull(failedChild);
                        var held = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(failedChild.Payload)
                            .OwnedObligations, o => o.ProtectionToken is not null);
                        Assert.Equal(lease.ProtectionToken, held.ProtectionToken);
                        Assert.Equal(lease.HolderKey, held.HolderKey);
                        Assert.Equal(lease.LeaseTickets, held.LeaseTickets);
                        Assert.True(failedChild.StreamVersion.Value < (await events.LoadCheckpointAsync(id, ct)).Value.StreamVersion.Value);
                    }
                    else if (timeout)
                    {
                        var status = (await events.LoadCheckpointAsync(id, ct)).Value;
                        Assert.True(status.Status == WorkflowInstanceStatus.Failed, $"{takeover} {status.Status} {status.LastStepPath}");
                    }
                }
            }
            Assert.True(await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.Epoch > original.Epoch, ct));
            if (queued)
            {
                Assert.True(released.Task.IsCompletedSuccessfully);
                probe.BeforeAttempt = null;
                probe.AfterAttempt = null;
                Assert.Equal("CancelledBeforeGrant", (await ObligationAsync(events, id, ct)).LeasePhase);
            }
            if (!waiting && !queued && !rejected && !drain)
            {
                await step.Signalled.Task.WaitAsync(ct);
                Assert.False(step.Return.Task.IsCompleted);
                Assert.Null(await authority.UpdateAuthorityAsync(id.Value, (row, _) =>
                    row.Activity[dispatched!.Dispatch.Id].Returned, ct));
                Assert.Equal(initial, await TicketsAsync());
                Assert.False((await pools.GetReleaseEvidenceAsync(token, ct)).HasValue);
                var prior = (await events.LoadCheckpointAsync(id, ct)).Value;
                Assert.Equal(child ? WorkflowInstanceStatus.Completed :
                    timeout ? WorkflowInstanceStatus.Failed : WorkflowInstanceStatus.CancellationRequested, prior.Status);
                if (timeout)
                {
                    Assert.Equal(DurableResourceLeaseObligationStatus.Quarantined, (await diagnostic.GetAsync(token, ct))!.Status);
                    await replacement.DriveAsync(next, ct);
                    Assert.Equal(0, count.Calls);
                }
                Assert.Equal(1, step.Calls);
                step.Return.TrySetResult(new StepResult.Completed());
                await step.Returned.Task.WaitAsync(ct);
            }
            else Assert.False(running.IsCompleted);

            resume.TrySetResult();
            captured.Release.TrySetResult();
            Assert.Equal(id, (await running.WaitAsync(ct)).InstanceId);
            if (dispatched is not null)
            {
                // A detached body's return can follow its logical outcome.
                // Wait for the exact provider receipt before the trusted stop.
                while (!await authority.UpdateAuthorityAsync(id.Value, (row, _) =>
                {
                    var actual = Assert.Single(row.Activity.Values);
                    Assert.Equal(dispatched.Dispatch, actual.Dispatch);
                    return actual.Returned is not null;
                }, ct)) await Task.Yield();
            }
            await replacement.DriveAsync(id, ct);
            var expected = scenario switch
            {
                LiveCase.QueuedDeadline133 => WorkflowInstanceStatus.TimedOut,
                LiveCase.MatchPayment129 or LiveCase.DrainLedger77 or LiveCase.ChildExpiry => WorkflowInstanceStatus.Completed,
                LiveCase.FailPair128 or LiveCase.LostLedger98 => WorkflowInstanceStatus.Failed,
                _ => WorkflowInstanceStatus.Cancelled
            };
            Assert.Equal(expected, (await events.LoadCheckpointAsync(id, ct)).Value.Status);
            Assert.Equal(waiting || queued ? 0 : 1, step.Calls);
            Assert.Equal(child ? 1 : 0, merged);
            if (expected == WorkflowInstanceStatus.Failed)
            {
                var item = await registry.GetRequiredHandle(flow.Reference).GetInstanceAsync(id, ct);
                Assert.Equal(rejected ? "INVALID" : "WF-STEP-TIMEOUT", (await item.GetSnapshotAsync(ct)).Failure?.Code);
            }
            var history = await events.LoadTailAsync(new(id), StreamVersion.Empty, ct);
            var bodies = history.OfType<WorkflowStepCompletedEvent>().Where(e => e.StepPath == "root/1/lease/0");
            if (drain) Assert.Single(bodies);
            else Assert.Empty(bodies);
            Assert.Single(history.OfType<WorkflowTerminalEvent>());
            Assert.Equal(expected == WorkflowInstanceStatus.Completed ? 1 : 0, history.OfType<WorkflowCompletedEvent>().Count());
            if (timeout || scenario == LiveCase.CancelBody90)
            {
                Assert.Equal(initial, await TicketsAsync());
                Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
                    await recovery.ConfirmProtectedWorkStoppedAsync(token, stop, ct));
                Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
                    await recovery.ConfirmProtectedWorkStoppedAsync(token, stop, ct));
            }
            if (queued)
                Assert.Single((await pools.ReleaseAsync(new(blocker, "block", clock.Now), ct)).ReleasedTickets);
            var disposition = (await pools.GetReleaseEvidenceAsync(token, ct)).Value;
            Assert.Equal(initial, disposition.ReleasedTickets.OrderBy(t => t.PoolName));
            Assert.Empty(await TicketsAsync());
            Assert.Equal(0, count.Calls);
            await ProtectedLeaseVisits.DriveAsync(replacement, next, events, ct);
            Assert.Equal(WorkflowInstanceStatus.Completed, (await events.LoadCheckpointAsync(next, ct)).Value.Status);
            Assert.Equal(1, count.Calls);
            foreach (var name in new[] { "X", "Y" })
            {
                var pool = (await pools.GetPoolAsync(name, ct)).Value;
                Assert.Empty(pool.HeldTickets);
                Assert.Empty(pool.QueuedWaiters);
                Assert.Equal(1, pool.AvailableCapacity);
            }

            async Task<ResourcePoolTicket[]> TicketsAsync()
            {
                var tickets = new List<ResourcePoolTicket>();
                foreach (var name in new[] { "X", "Y" })
                    tickets.AddRange((await pools.GetPoolAsync(name, ct)).Value.HeldTickets.Where(t => t.HolderInstanceId.Equals(id)));
                return tickets.ToArray();
            }
        }
        finally
        {
            step.Return.TrySetResult(new StepResult.Completed());
            resume.TrySetResult();
            captured.Release.TrySetResult();
            projection.Resume.TrySetResult();
            if (!running.IsCompleted) await Task.WhenAny(running).WaitAsync(ct);
        }

        // A stalled host can end the starting visit after the admission commit, before the
        // body enters. Resume it up to the submitter's cut; the peer drives from there.
        async Task<StartOrGetResult> StartToCutAsync()
        {
            var start = await ProtectedLeaseVisits.StartAsync(submission, starter, $"owner-{partition}",
                flow.DefinitionId, flow.DefinitionVersion, 1, DateTimeOffset.UtcNow, ct);
            await ProtectedLeaseVisits.DriveAsync(starter, start.InstanceId!, events, ct, () => paused.IsCompleted);
            return start;
        }
    }

    private sealed class LiveAppend(bool queued, CancellationToken ct) : DagEventStoreProbe
    {
        internal TaskCompletionSource<InstanceId> Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            var result = await base.AppendAsync(batch, token);
            if (!result.IsFailure && (queued
                ? batch.Checkpoint?.LastStepPath?.EndsWith(":lease-queued", StringComparison.Ordinal) == true
                : batch.Events.Any(e => e is WorkflowWaitRegisteredEvent { EventName: "payment" })))
            {
                Held.TrySetResult(batch.StreamId.InstanceId);
                await Release.Task.WaitAsync(ct);
            }
            return result;
        }
    }

    private sealed class InvalidInvoice() : OrcaCoreException("INVALID", "Invalid invoice");

    private sealed class LiveLedger(CancellationToken ct) : IStep<int>
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Guid> refusals = new();
        private Guid correlation;

        // This simulated ledger decides refusal and durably exposes the decision
        // to both test hosts before returning the otherwise ordinary typed error.
        internal void RejectBeforePosting()
        {
            Assert.NotEqual(Guid.Empty, correlation);
            Assert.True(refusals.TryAdd(correlation, Guid.NewGuid()));
            Return.SetResult(new StepResult.Failed(new InvalidInvoice()));
        }

        internal ValueTask<(string Verdict, Guid Receipt)?> LookupAsync(Guid dispatch, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult<(string, Guid)?>(refusals.TryGetValue(dispatch, out var id)
                ? ("Rejected", id) : null);
        }

        internal int Calls;
        internal TaskCompletionSource<InstanceId> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Signalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<StepResult> Return { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            using var watching = token.Register(() => Signalled.TrySetResult());
            correlation = ProtectedEffectProbe.Correlation;
            Entered.TrySetResult(context.Execution.WorkflowInstanceId);
            try { return await Return.Task.WaitAsync(ct); }
            finally { Returned.TrySetResult(); }
        }
    }

    private sealed class LiveRead(IWorkflowProjectionStore inner) : IWorkflowProjectionStore
    {
        internal bool Pause;
        internal TaskCompletionSource Captured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<Option<WorkflowProjectionSnapshot>> GetAsync(InstanceId instance, CancellationToken token)
        {
            var captured = await inner.GetAsync(instance, token);
            if (Pause && Captured.TrySetResult()) await Resume.Task.WaitAsync(token);
            return captured;
        }
        public Task ApplyAsync(IReadOnlyList<ProjectionWrite> operations, CancellationToken token) => inner.ApplyAsync(operations, token);
        public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(DefinitionId? definition, EventName name,
            CorrelationId correlation, CancellationToken token) => inner.FindActiveWaitsAsync(definition, name, correlation, token);
        public Task<IReadOnlyList<WorkflowProjectionSnapshot>> ListLeaseRecoveryCandidatesAsync(CancellationToken token) =>
            inner.ListLeaseRecoveryCandidatesAsync(token);
    }
}
