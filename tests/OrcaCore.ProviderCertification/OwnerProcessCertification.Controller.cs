using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class OwnerProcessCertification
{
    public static async Task RunAsync(Cut cut, string connection, Type workerType,
        Func<string, string, IServiceCollection> services, Type providerType,
        Func<string, CancellationToken, Task>? createSchema = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        var root = Environment.GetEnvironmentVariable("ORCA_OWNER_PROCESS_OUTPUT") ??
            Path.Combine(Path.GetTempPath(), "orca-owner-process");
        // Both transfers suspend the old worker at the same append. Limit only the successor.
        var singleCommand = cut == Cut.SameVersionBudgetExhausted;
        var p = new Scenario(singleCommand ? Cut.SameVersion : cut, schema,
            Path.Combine(root, $"{providerType.Name}-{cut}-{schema}"), Guid.NewGuid());
        Directory.CreateDirectory(p.Directory);
        if (createSchema is not null) await createSchema(schema, token);
        await using var host = new Host(services(connection, schema), p, false, token,
            singleCommand ? DurableDriverBudget.Default with { MaxCommandsPerSegment = 1 } : null);
        await host.InitializeAsync(providerType, token);
        await using var worker = new Worker(workerType, connection, p);
        if (p.ResourceReturn)
        {
            await VerifyReturnAsync(host, worker, p, token);
            return;
        }
        await worker.ExpectAsync("cut", token);
        var marker = Read<Marker>(p.FileName("cut"));
        Assert.Equal((worker.Id, p.Definition, p.Cut), (marker.Pid, marker.Definition, marker.Cut));
        var id = InstanceId.Parse(marker.Instance.ToString());

        if (p.Parking)
        {
            await worker.KillAsync();
            var stopped = await host.ReadAsync(id, token);
            Assert.NotNull(Assert.Single(stopped.Activity.Values).Returned);
            if (cut == Cut.AfterParking)
            {
                var wait = Assert.Single(stopped.OrdinaryWaits!.Values);
                Assert.Equal(OrdinaryBlock.Window, wait.Reason);
                Assert.DoesNotContain(wait.Request.Dispatch.Operation, stopped.Attempts!.Keys);
            }
            else Assert.Null(stopped.OrdinaryWaits);
            Assert.Empty(Directory.GetFiles(p.Directory, "entry-*"));
            host.AdvanceTo((await host.Authority.UtcNowAsync(token)).AddMinutes(4));
            await DiscoverAsync(host, id, token);
            var recovered = await host.ReadAsync(id, token);
            Assert.Null(recovered.OrdinaryWaits);
            Assert.Equal(2, recovered.Activity.Count);
            Assert.Equal(2, recovered.Activity.Values.Select(x => x.Dispatch.Grant.Boot).Distinct().Count());
            var entry = Read<Submission>(Assert.Single(Directory.GetFiles(p.Directory, "entry-*")));
            Assert.Equal((Environment.ProcessId, 1), (entry.Pid, entry.Attempt));
            Assert.Equal(WorkflowInstanceStatus.Completed,
                Assert.Single((await host.HistoryAsync(id, token)).OfType<WorkflowTerminalEvent>()).Status);
            Write(p.FileName("verified.json"), new { worker = worker.Id, controller = Environment.ProcessId,
                marker.Instance, entry, cut = cut.ToString() });
            return;
        }

        if (p.Cut == Cut.SameVersion) await TransferAsync(host, worker, p, id, singleCommand, token);
        else if (p.Control) await ControlAsync(host, worker, p, id, token);
        else await CrashAsync(host, worker, p, marker, id, token);

        var history = await host.HistoryAsync(id, token);
        var actual = Assert.Single(history.OfType<WorkflowTerminalEvent>()).Status;
        Assert.Equal(actual == WorkflowInstanceStatus.Completed ? 1 : 0, history.OfType<WorkflowCompletedEvent>().Count());
        var expected = cut switch
        {
            Cut.Forced => WorkflowInstanceStatus.Terminated,
            Cut.ExpiredBeforeEntry => WorkflowInstanceStatus.Failed,
            _ when p.Control => WorkflowInstanceStatus.Cancelled,
            _ => WorkflowInstanceStatus.Completed
        };
        Assert.Equal(expected, actual);
        Assert.Equal(expected, (await host.Events.LoadCheckpointAsync(id, token)).Value.Status);
        var final = await host.ReadAsync(id, token);
        // A resource acquisition can also complete a step. Only a result
        // carrying the dispatch decision settles this physical invocation.
        if (!p.Protected)
            Assert.Equal(expected == WorkflowInstanceStatus.Completed ? 1 : 0, history.OfType<WorkflowStepCompletedEvent>().Count());
        var results = Directory.GetFiles(p.Directory, "result-*").Select(Read<Guid>).ToArray();
        if (expected == WorkflowInstanceStatus.Completed)
            Assert.NotNull(final.Activity[Assert.Single(results)].Returned);
        else Assert.Empty(results);
        Assert.True(final.Terminal);
        Assert.Null(final.AcknowledgeBy);
        var entries = Directory.GetFiles(p.Directory, "entry-*").Select(Read<Submission>).ToArray();
        var submits = Directory.GetFiles(p.Directory, "submit-*").Select(Read<Submission>).ToArray();
        Assert.All(entries, entry => Assert.Equal(1, entry.Attempt));
        if (expected == WorkflowInstanceStatus.Completed)
        {
            Assert.Single(entries.Select(e => e.Operation).Distinct());
            Assert.Equal(p.Cut is Cut.BeforeSubmission or Cut.AfterSubmission or Cut.BeforeReceipt or Cut.AfterReceipt or
                Cut.BeforeResult or Cut.SameVersion ? 2 : 1, entries.Length);
            Assert.Equal(cut == Cut.BeforeSubmission ? 1 : entries.Length, submits.Length);
            Assert.Equal(entries[0].Operation, Read<Submission>(p.FileName("effect")).Operation);
            if (p.CommittedAdmission)
            {
                var unused = Assert.Single(final.Activity.Values, a => !a.EntryConfirmed);
                var replacement = Assert.Single(final.Activity.Values, a => a.EntryConfirmed);
                Assert.NotEqual(unused.Dispatch.Id, replacement.Dispatch.Id);
                Assert.Null(unused.Returned);
                // Only concurrency-limited policies retain an active permit to
                // reclaim. The spent start outlives the dead owner in both cases.
                Assert.True(unused.OrdinaryUntil <= final.Floor);
                Assert.False(final.ConfirmOrdinary(unused.Dispatch, final.Floor));
                if (p.Cut == Cut.AfterOrdinaryCommit) Assert.True(unused.OrdinaryExpired);
                Assert.NotNull(replacement.Returned);
                Assert.Null(final.OrdinaryWaits);
                Assert.Equal(Environment.ProcessId, Assert.Single(entries).Pid);
            }
            if (p.CommittedAdmission || p.Cut is Cut.AfterDispatch or Cut.BeforeSubmission or Cut.AfterSubmission or Cut.BeforeReceipt or
                Cut.AfterReceipt or Cut.BeforeResult or Cut.SameVersion)
            {
                Assert.Equal(2, final.Activity.Count);
                Assert.Single(final.Activity.Values.Select(a => (a.Dispatch.Operation, a.Dispatch.Generation,
                    a.Dispatch.Attempt, a.Dispatch.Deadline)).Distinct());
                Assert.Equal(2, final.Activity.Values.Select(a => a.Dispatch.Grant.Boot).Distinct().Count());
            }
        }
        else if (cut == Cut.ExpiredBeforeEntry)
        {
            Assert.Empty(entries);
            Assert.Empty(submits);
            Assert.False(File.Exists(p.FileName("effect")));
        }
        else
        {
            Assert.Equal(worker.Id, Assert.Single(entries).Pid);
            Assert.Equal(worker.Id, Assert.Single(submits).Pid);
        }
        Write(p.FileName("verified.json"), new
        {
            cut = cut.ToString(), worker = worker.Id, controller = Environment.ProcessId, marker.Instance,
            final.Epoch, dispatches = final.Activity.Count, receipts = final.Activity.Values.Count(a => a.Returned is not null),
            entries, submits, status = actual.ToString()
        });
        Console.WriteLine($"Owner {cut} A={worker.Id} B={Environment.ProcessId} {actual} evidence={p.Directory}");
    }

    private static async Task CrashAsync(Host host, Worker worker, Scenario p, Marker marker, InstanceId id, CancellationToken token)
    {
        Task<InstanceAuthority>? blocked = null;
        if (p.Cut is Cut.BeforeDispatch or Cut.BeforeReceipt)
        {
            blocked = host.ReadAsync(id, token).AsTask();
            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, token);
            Assert.False(blocked.IsCompleted);
        }
        if (p.Cut == Cut.StaleAcknowledgement) await worker.SuspendAsync(true, token);
        else await worker.KillAsync();
        var state = await (blocked ?? host.ReadAsync(id, token).AsTask());
        var history = await host.HistoryAsync(id, token);
        if (p.Cut == Cut.BeforeDispatch) Assert.Empty(state.Activity);
        else
        {
            var evidence = Assert.Single(state.Activity.Values);
            Assert.Equal(p.Cut is Cut.AfterReceipt or Cut.BeforeResult or Cut.AfterResult or
                Cut.BeforePublication or Cut.AfterPublication or Cut.BeforeAcknowledgement or Cut.AfterAcknowledgement or
                Cut.StaleAcknowledgement,
                evidence.Returned is not null);
            Assert.Equal(p.Cut == Cut.ExpiredBeforeEntry, evidence.Dispatch.Deadline is not null);
        }
        Assert.Equal(p.Ack || p.Cut == Cut.AfterPublication, state.Terminal);
        Assert.Equal(p.Ack || p.Cut is Cut.AfterResult or Cut.BeforePublication or Cut.AfterPublication,
            history.Any(e => e is WorkflowStepCompletedEvent));
        if (p.CommittedAdmission)
        {
            // The child was killed after AppendAsync committed and before
            // returning to the engine. No step or downstream call took place.
            var grant = Assert.Single(state.Activity.Values);
            Assert.NotNull(grant.Ordinary);
            Assert.False(grant.EntryConfirmed);
            Assert.Empty(Directory.GetFiles(p.Directory, "entry-*"));
            host.AdvanceTo((await host.Authority.UtcNowAsync(token)).AddSeconds(90));
            Assert.Contains(id.Value, await host.Authority.DiscoverExpiredAsync(10, token));
            await host.Runtime.DriveAsync(id, DurableDriveMode.Required, token);
            var blockedByCharge = await host.ReadAsync(id, token);
            var wait = Assert.Single(blockedByCharge.OrdinaryWaits!.Values);
            Assert.Equal(OrdinaryBlock.Window, wait.Reason);
            Assert.Equal(grant.Dispatch.Id, Assert.Single(blockedByCharge.Activity.Values).Dispatch.Id);
            Assert.Empty(Directory.GetFiles(p.Directory, "submit-*"));
        }
        var later = (await host.Authority.UtcNowAsync(token)).AddMinutes(6);
        host.AdvanceTo(later);
        if (p.Ack)
        {
            var claim = new OutboxRecordId(marker.Claim);
            var acknowledged = p.Cut == Cut.AfterAcknowledgement;
            Assert.Equal(acknowledged ? OutboxRecordState.Dispatched : OutboxRecordState.Claimed,
                (await host.Outbox.GetStateAsync(claim, token)).Value);
            var available = await host.Outbox.ClaimAsync(Request(later) with { Capabilities = host.Runtime.Capabilities }, token);
            if (acknowledged) Assert.DoesNotContain(available, x => x.OutboxRecordId == claim);
            else Assert.Equal(marker.Attempt + 1, Assert.Single(available, x => x.OutboxRecordId == claim).DispatchAttempt);
            if (p.Cut == Cut.StaleAcknowledgement)
            {
                Write(p.FileName("resume"), true);
                await worker.SuspendAsync(false, token);
                await worker.ExpectPassAsync(token);
                Assert.Equal(marker.Attempt, Read<int>(p.FileName($"rejected-{claim}")));
                Assert.Equal(OutboxRecordState.Claimed, (await host.Outbox.GetStateAsync(claim, token)).Value);
            }
            Assert.False(await host.Outbox.ReleaseAsync(claim, marker.Attempt, token));
            Assert.False(await host.Outbox.MarkAsync(claim, marker.Attempt, OutboxRecordState.Dispatched, token));
            foreach (var item in available)
                Assert.True(await host.Outbox.ReleaseAsync(item.OutboxRecordId, item.DispatchAttempt, token));
            await new DurableContinuationPump(host.Outbox, host.Runtime, host.Processor).PumpOnceAsync(Request(later), token);
            Assert.Equal(OutboxRecordState.Dispatched, (await host.Outbox.GetStateAsync(claim, token)).Value);
        }
        else if (!state.Terminal) await DiscoverAsync(host, id, token);
        await host.Runtime.DriveAsync(id, DurableDriveMode.RequiredShared, token);
    }

    private static async Task VerifyReturnAsync(Host host, Worker worker, Scenario p, CancellationToken token)
    {
        await worker.ExpectAsync("holding", token);
        var holder = InstanceId.Parse(Read<Guid>(p.FileName("holding")).ToString());
        var waiter = await host.StartWaiterAsync(token);
        var pending = await host.ReadAsync(waiter, token);
        var parked = Assert.Single(pending.OrdinaryWaits!.Values);
        Assert.Equal(OrdinaryBlock.Capacity, parked.Reason);
        Assert.True(parked.Due > Host.ReturnTime);
        Assert.Empty(pending.Activity);
        Assert.DoesNotContain(waiter.Value, await host.Authority.DiscoverExpiredAsync(10, token));
        Write(p.FileName("release"), true);
        await worker.ExpectAsync("cut", token);
        var marker = Read<Marker>(p.FileName("cut"));
        Assert.Equal((worker.Id, p.Definition, p.Cut, holder.Value),
            (marker.Pid, marker.Definition, marker.Cut, marker.Instance));
        await worker.KillAsync();

        // No handoff message, direct drive or advance to the normal expiry.
        // The only way to find the waiter early is a committed due mark.
        var committed = p.Cut == Cut.AfterResourceReturn;
        var eligible = await host.Authority.DiscoverExpiredAsync(10, token);
        Assert.Equal(committed, eligible.Contains(waiter.Value));
        var receipt = Assert.Single((await host.ReadAsync(holder, token)).Activity.Values);
        Assert.Equal(committed, receipt.Returned is not null);
        if (!committed)
        {
            host.AdvanceTo(parked.Due.AddTicks(-10));
            Assert.DoesNotContain(waiter.Value, await host.Authority.DiscoverExpiredAsync(10, token));
            host.AdvanceTo(parked.Due);
        }
        await DiscoverAsync(host, waiter, token);
        var entry = Read<Submission>(Assert.Single(Directory.GetFiles(p.Directory, $"entry-{waiter.Value:N}-*")));
        Assert.Equal((Environment.ProcessId, 1), (entry.Pid, entry.Attempt));
        var completed = await host.ReadAsync(waiter, token);
        Assert.Null(completed.OrdinaryWaits);
        Assert.NotNull(Assert.Single(completed.Activity.Values).Returned);

        // The killed process never published its result. Recover that
        // workflow as well, preserving the operation on physical replay.
        host.AdvanceTo(parked.Due.AddMinutes(1));
        if (!(await host.ReadAsync(holder, token)).Terminal) await DiscoverAsync(host, holder, token);
        var executions = Directory.GetFiles(p.Directory, $"entry-{holder.Value:N}-*").Select(Read<Submission>).ToArray();
        Assert.Equal(2, executions.Length);
        Assert.Single(executions.Select(x => x.Operation).Distinct());
        Assert.All(executions, e => Assert.Equal(1, e.Attempt));
        foreach (var current in new[] { holder, waiter })
        {
            Assert.Equal(WorkflowInstanceStatus.Completed,
                Assert.Single((await host.HistoryAsync(current, token)).OfType<WorkflowTerminalEvent>()).Status);
            Assert.Null((await host.ReadAsync(current, token)).OrdinaryWaits);
        }
        Write(p.FileName("verified.json"), new { marker, waiter = waiter.Value, parked.Due,
            committed, eligible, entry, executions });
    }

    private static async Task DiscoverAsync(Host host, InstanceId id, CancellationToken token)
    {
        // No new workflow request, continuation claim or local signal.
        Assert.Contains(id.Value, await host.Authority.DiscoverExpiredAsync(10, token));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var failures = new ConcurrentQueue<Exception>();
        var pump = new DurableContinuationPump(host.Outbox, host.Runtime, host.Processor);
        var recovery = pump.RecoverExpiredAsync(10, TimeSpan.FromMilliseconds(50), failures.Enqueue, stop.Token, token);
        try
        {
            while (!(await host.ReadAsync(id, token)).Terminal)
            {
                if (failures.TryPeek(out var error)) throw new InvalidOperationException("Recovery failed.", error);
                await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, token);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await recovery;
        }
        Assert.Empty(failures);
    }

    private static async Task TransferAsync(Host host, Worker worker, Scenario p, InstanceId id,
        bool singleCommand, CancellationToken token)
    {
        await worker.SuspendAsync(true, token);
        var old = await host.ReadAsync(id, token);
        var checkpoint = (await host.Events.LoadCheckpointAsync(id, token)).Value;
        var ticket = Assert.Single((await host.Pools.GetPoolAsync("X", token)).Value.HeldTickets);
        Assert.NotNull(Assert.Single(old.Activity.Values).Returned);
        var priorGrant = Assert.IsType<ExecutionGrant>(old.Current);
        host.AdvanceTo(old.Until);
        Assert.Null(await host.Authority.UpdateAuthorityAsync(id.Value, (row, now) => row.Renew(priorGrant, now), token));
        // Reject expiry under lock, then move the provider clock backwards before
        // takeover. The persisted floor must still reject the identical old grant.
        host.AdvanceTo(old.Until.AddHours(-1));
        Assert.Null(await host.Authority.UpdateAuthorityAsync(id.Value, (row, now) => row.Renew(priorGrant, now), token));
        await using (var taken = await DurableInstanceOwner.TryTakeAsync(host.Processor.Runtime, id, InstanceControl.None, token))
        {
            Assert.NotNull(taken);
            Assert.True(taken.Grant.Epoch > old.Epoch);
            Write(p.FileName("resume"), true);
            await worker.SuspendAsync(false, token);
            await worker.ExpectAsync("rejected", token);
            Assert.Equal(taken.Grant.Epoch, Read<long>(p.FileName("rejected")));
            Assert.Equal(taken.Grant.Epoch, (await host.ReadAsync(id, token)).Current!.Epoch);
            Assert.Equal(checkpoint.StreamVersion, (await host.Events.LoadCheckpointAsync(id, token)).Value.StreamVersion);
            Assert.Equal(ticket, Assert.Single((await host.Pools.GetPoolAsync("X", token)).Value.HeldTickets));
            await worker.ExpectAsync("resumed", token);
        }
        host.AdvanceTo(old.Until.AddSeconds(1));
        var result = await host.Runtime.DriveAsync(id, token);
        // A bounded turn can commit the replay result before it can finish the lease scope.
        // Use actual queued continuations so a missing recovery signal fails the test.
        if (singleCommand || !(await host.ReadAsync(id, token)).Terminal)
        {
            Assert.Equal(DurableSegmentOutcome.BudgetExhausted, result.Outcome);
            Assert.True(result.CommittedProgress);
            var pump = new DurableContinuationPump(host.Outbox, host.Runtime, host.Processor);
            var expectPendingResult = singleCommand;
            while (!(await host.ReadAsync(id, token)).Terminal)
            {
                Assert.Equal(ticket, Assert.Single((await host.Pools.GetPoolAsync("X", token)).Value.HeldTickets));
                // The next turn can quarantine the ticket before terminal publication.
                if (expectPendingResult && (await host.HistoryAsync(id, token)).OfType<WorkflowStepCompletedEvent>().Any())
                {
                    var pending = (await host.Events.LoadCheckpointAsync(id, token)).Value;
                    Assert.Equal("AmbiguousHeld",
                        Assert.Single(DurableExecutionEnvelopeV2.Deserialize(pending.Payload).OwnedObligations).LeasePhase);
                    expectPendingResult = false;
                }
                var request = Request(await host.Authority.UtcNowAsync(token));
                Assert.True(await pump.PumpOnceAsync(request, token) > 0, "Missing recovery continuation.");
            }
            Assert.False(expectPendingResult, "Missing the nonterminal checkpoint after replay.");
        }
        await worker.ExpectPassAsync(token);
        var successor = Read<Guid>(p.FileName("substitution-rejected"));
        Assert.Equal(successor, Read<Guid>(p.FileName($"result-{Environment.ProcessId}")));
        // The old body returned. Its external submission is still ambiguous.
        // A successful redispatch cannot settle the original ticket.
        var final = (await host.Events.LoadCheckpointAsync(id, token)).Value;
        Assert.Equal("Quarantined", Assert.Single(DurableExecutionEnvelopeV2.Deserialize(final.Payload).OwnedObligations).LeasePhase);
        Assert.Equal(ticket, Assert.Single((await host.Pools.GetPoolAsync("X", token)).Value.HeldTickets));
    }
}
