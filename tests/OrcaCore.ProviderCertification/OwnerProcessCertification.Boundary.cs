using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting.Tests;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class OwnerProcessCertification
{
    private sealed class Gate(Scenario scenario, bool original, CancellationToken token)
    {
        private int stopped;
        internal bool Stopped => stopped != 0;
        internal PhysicalDispatch? Dispatch { get; set; }
        internal Task WaitForDuplicateAsync() => WaitAsync(PathFor("duplicate"), token);
        internal TaskCompletionSource<InstanceId> InBody { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool ResourceReturn => scenario.ResourceReturn;
        internal bool Is(Cut cut) => original && scenario.Cut == cut;
        internal string PathFor(string name) => scenario.FileName(name);

        internal async Task StopAsync(Cut cut, Guid instance, Guid claim = default, int attempt = 0)
        {
            if (!Is(cut) || Interlocked.Exchange(ref stopped, 1) != 0) return;
            Write(PathFor("cut"), new Marker(Environment.ProcessId, scenario.Definition, cut, instance, claim, attempt));
            await WaitAsync(PathFor("resume"), token);
        }
    }

    private sealed class Boundary(IWorkflowEventStore store, IInstanceAuthorityStore authority,
        IResourcePoolStore pools, Gate gate)
        : DagEventStoreProbe, IWorkflowStartIdempotencyStore, IOrdinaryAdmissionStore
    {
        private int dropped;
        private int proposals;
        public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(string key, CancellationToken token) =>
            ((IWorkflowStartIdempotencyStore)store).GetStartedAsync(key, token);
        public ValueTask<IReadOnlyList<Guid>> DiscoverExpiredAsync(int limit, CancellationToken token, Guid? after = null) =>
            authority.DiscoverExpiredAsync(limit, token, after);
        public ValueTask<DateTimeOffset> UtcNowAsync(CancellationToken token) => authority.UtcNowAsync(token);

        public async ValueTask<T> UpdateAuthorityAsync<T>(Guid id,
            Func<InstanceAuthority, DateTimeOffset, T> apply, CancellationToken token)
        {
            var admitted = false;
            var resourceReturn = false;
            var returned = false;
            var repeat = false;
            var result = await authority.UpdateAuthorityAsync(id, (row, now) =>
            {
                var prior = row.Activity.Count;
                var receipt = gate.Dispatch is { } entry ? row.Activity[entry.Id].Returned : null;
                var value = apply(row, now);
                resourceReturn = gate.ResourceReturn && value is ValueTuple<bool, OrdinaryRelease?, bool> receiptResult &&
                    receiptResult is (true, not null, false) && row.ReleasedResources is not null &&
                    row.Activity.Values.Any(a => a.Returned is not null);
                if (resourceReturn && gate.Is(Cut.BeforeResourceReturn))
                    gate.StopAsync(Cut.BeforeResourceReturn, id).GetAwaiter().GetResult();
                admitted = row.Activity.Count > prior;
                if (admitted)
                {
                    gate.Dispatch = row.Activity.Values.Single(a => !a.Residual).Dispatch;
                    // Before cuts retain the provider lock. Death rolls back the transaction.
                    if (gate.Is(Cut.BeforeDispatch)) gate.StopAsync(Cut.BeforeDispatch, id).GetAwaiter().GetResult();
                }
                if (gate.Dispatch is { } dispatch && row.Activity[dispatch.Id].Returned is not null)
                {
                    returned = receipt is null;
                    if (returned && gate.Is(Cut.BeforeReceipt))
                        gate.StopAsync(Cut.BeforeReceipt, id).GetAwaiter().GetResult();
                    if (!returned && gate.Is(Cut.LiveRollback) && dropped == 1 &&
                        value is ValueTuple<bool, OrdinaryRelease?, bool> replay)
                    {
                        // A repeat acknowledges the original receipt without a new wake or overlap.
                        Assert.True(replay is (true, null, false));
                        Assert.Equal(receipt, row.Activity[dispatch.Id].Returned);
                        repeat = true;
                    }
                }
                return value;
            }, token);
            // The store has committed. The runtime cannot signal its scheduler
            // until we hand the reply back to ReturnedAsync.
            if (resourceReturn) await gate.StopAsync(Cut.AfterResourceReturn, id);
            if (admitted)
            {
                await gate.StopAsync(Cut.AfterDispatch, id);
                await gate.StopAsync(Cut.ExpiredBeforeEntry, id);
            }
            if (returned)
            {
                await gate.StopAsync(Cut.AfterReceipt, id);
                if (gate.Is(Cut.LiveRollback) && Interlocked.Exchange(ref dropped, 1) == 0)
                {
                    Write(gate.PathFor("lost"), id);
                    throw new IOException("Injected lost response after committing the physical return.");
                }
            }
            if (repeat && Interlocked.Exchange(ref dropped, 2) == 1)
            {
                Write(gate.PathFor("retried"), id);
                await gate.WaitForDuplicateAsync();
            }
            return result;
        }

        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            var id = batch.StreamId.InstanceId;
            var step = batch.OwnerDecision is not null && batch.Events.Any(e => e is WorkflowStepCompletedEvent);
            var terminal = batch.Events.Any(e => e is WorkflowCompletedEvent or WorkflowTerminalEvent);
            var control = batch.Events.Any(e => e is WorkflowCancellationRequestedEvent);
            if (step)
            {
                await gate.StopAsync(Cut.BeforeResult, id.Value);
                await gate.StopAsync(Cut.SameVersion, id.Value);
            }
            if (terminal) await gate.StopAsync(Cut.BeforePublication, id.Value);
            if (control) await gate.StopAsync(Cut.BeforeControlAppend, id.Value);
            if (batch.Parking is not null && Interlocked.Increment(ref proposals) == 2)
                await gate.StopAsync(Cut.BeforeParking, id.Value);
            var result = await base.AppendAsync(batch, token);
            if (result.IsSuccess && result.Value.Parked is not null)
                await gate.StopAsync(Cut.AfterParking, id.Value);
            if (batch.Ordinary is not null && result.IsSuccess && result.Value.Parked is null)
            {
                await gate.StopAsync(Cut.AfterOrdinaryCommit, id.Value);
                await gate.StopAsync(Cut.AfterRateOnlyCommit, id.Value);
            }
            if (step && gate.Is(Cut.SameVersion))
            {
                Assert.True(result.IsFailure);
                Assert.Equal("Workflow execution authority was superseded.", result.Error.Message);
                var stale = Assert.IsType<ExecutionGrant>(batch.Owner);
                var retained = await authority.UpdateAuthorityAsync(id.Value, (row, time) =>
                {
                    Assert.NotEqual(stale.Boot, row.Current!.Boot);
                    Assert.True(row.Epoch > stale.Epoch);
                    Assert.False(row.Release(stale, time, false));
                    Assert.Null(row.Renew(stale, time));
                    Assert.False(row.RecordReturn(gate.Dispatch! with { Grant = row.Current }, time));
                    return row.Current;
                }, token);
                Assert.NotNull(retained);
                var ticket = Assert.Single((await pools.GetPoolAsync("X", token)).Value.HeldTickets);
                Assert.Equal(id, ticket.HolderInstanceId);
                Assert.Equal(stale.Epoch, GovernanceFence.Owner.Value!.Epoch);
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    pools.ReleaseAsync(new(id, ticket.HolderKey, DateTimeOffset.UtcNow), token));
                Assert.Equal("Protected release requires a committed settlement intent.", failure.Message);
                // Also exercise the lower provider fence with the captured, now superseded grant.
                var revision = GovernanceFence.CurrentRevision.Value;
                try
                {
                    GovernanceFence.CurrentRevision.Value = null;
                    var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        pools.ReleaseAsync(new(id, ticket.HolderKey, DateTimeOffset.UtcNow), token));
                    Assert.Contains("could not serialize", rejected.Message, StringComparison.Ordinal);
                }
                finally { GovernanceFence.CurrentRevision.Value = revision; }
                Assert.Equal(ticket, Assert.Single((await pools.GetPoolAsync("X", token)).Value.HeldTickets));
                Write(gate.PathFor("rejected"), retained.Epoch);
            }
            if (result.IsSuccess)
            {
                if (step)
                {
                    var name = gate.ResourceReturn ? $"result-{id.Value:N}" : $"result-{Environment.ProcessId}";
                    Write(gate.PathFor(name), batch.OwnerDecision!.Dispatch.Id);
                    await gate.StopAsync(Cut.AfterResult, id.Value);
                }
                if (terminal) await gate.StopAsync(Cut.AfterPublication, id.Value);
                if (control) await gate.StopAsync(Cut.AfterControlAppend, id.Value);
            }
            return result;
        }
    }

    private sealed class Acknowledgement(IWorkflowOutboxStore port, Gate gate, InstanceId instance) : IWorkflowOutboxStore
    {
        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int maxCount, CancellationToken token) =>
            port.ClaimAsync(maxCount, token);
        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token) =>
            port.ClaimAsync(request, token);
        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) =>
            port.GetStateAsync(id, token);
        public Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token) =>
            port.ReleaseAsync(id, attempt, token);
        public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) =>
            port.MarkPoisonedAsync(id, attempt, code, detail, token);

        public async Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token)
        {
            Assert.Equal(OutboxRecordState.Dispatched, state);
            await gate.StopAsync(Cut.BeforeAcknowledgement, instance.Value, id.Value, attempt);
            if (gate.Is(Cut.StaleAcknowledgement))
            {
                await gate.StopAsync(Cut.StaleAcknowledgement, instance.Value, id.Value, attempt);
                Assert.False(await port.ReleaseAsync(id, attempt, token));
                Assert.False(await port.MarkAsync(id, attempt, state, token));
                Write(gate.PathFor($"rejected-{id}"), attempt);
                return false;
            }
            var committed = await port.MarkAsync(id, attempt, state, token);
            Assert.True(committed);
            await gate.StopAsync(Cut.AfterAcknowledgement, instance.Value, id.Value, attempt);
            return committed;
        }
    }
}
