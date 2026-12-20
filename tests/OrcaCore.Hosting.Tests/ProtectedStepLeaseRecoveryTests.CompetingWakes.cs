using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed partial class ProtectedStepLeaseRecoveryTests
{
    private sealed class WakeAppendProbe(InstanceId waiter, StreamVersion version) : DagEventStoreProbe,
        IWorkflowStartIdempotencyStore, IWorkflowInboxStore
    {
        internal TaskCompletionSource<ProviderCommitBatch> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource EnterProvider { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // The command processor discovers these provider capabilities on its event-store instance.
        private IWorkflowInboxStore Inbox => (IWorkflowInboxStore)Inner;
        public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(string key, CancellationToken token) =>
            ((IWorkflowStartIdempotencyStore)Inner).GetStartedAsync(key, token);
        public Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(string key, CancellationToken token) =>
            Inbox.GetStartIntentAsync(key, token);
        public Task<Option<InboxRecord>> GetAsync(InstanceId id, EventId eventId, CancellationToken token) =>
            Inbox.GetAsync(id, eventId, token);
        public Task<Option<InboxRecord>> GetByEventIdAsync(EventId eventId, CancellationToken token) =>
            Inbox.GetByEventIdAsync(eventId, token);
        public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(InboxMatchRequest request, CancellationToken token) =>
            Inbox.GetMatchSnapshotAsync(request, token);
        public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(long after, int count, CancellationToken token) =>
            Inbox.ListReceivedAsync(after, count, token);
        public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(DateTimeOffset at, int count, CancellationToken token) =>
            Inbox.ListHandoffRetriesAsync(at, count, token);

        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            if (waiter.Equals(batch.StreamId.InstanceId) && batch.ExpectedVersion == version && Ready.TrySetResult(batch))
                await EnterProvider.Task.WaitAsync(token);
            return await base.AppendAsync(batch, token);
        }
    }

    private static async Task RacePromotedWaiterAsync(InstanceId waiter, StreamVersion version, WaitId waitId,
        EventId grant, ResourcePoolTicket ticket, string wakePath, Func<DagEventStoreProbe, Task> ingress,
        Func<DagEventStoreProbe, Task> redrive, Action releaseBody, Func<Task> verifyWinnerSettled, CancellationToken token)
    {
        var winner = new WakeAppendProbe(waiter, version);
        var loser = new WakeAppendProbe(waiter, version);
        var grantWins = wakePath == "GrantEventWins";
        var winnerCall = grantWins ? ingress(winner) : redrive(winner);
        var loserCall = Task.CompletedTask;
        try
        {
            var timeout = TimeSpan.FromSeconds(30);
            if (await Task.WhenAny(winner.Ready.Task, winnerCall).WaitAsync(timeout, token) == winnerCall)
            {
                await winnerCall;
                Assert.Fail("The first activation returned before offering a wake append.");
            }
            var batch = await winner.Ready.Task;
            if (grantWins)
            {
                var matched = Assert.Single(batch.Events.OfType<WorkflowWaitMatchedEvent>());
                Assert.Equal(waitId, matched.WaitId);
                Assert.Equal(grant, matched.MatchedEventId);
            }
            else
            {
                Assert.Equal(waitId, Assert.Single(batch.Events.OfType<WorkflowWaitCancelledEvent>()).WaitId);
                var acquired = Assert.Single(batch.Events.OfType<WorkflowResourcePoolAcquiredEvent>());
                Assert.Equal(ticket, Assert.Single(acquired.Tickets));
            }

            // Replaying the same events at the *current* stream version without
            // the activation grant must fail, even through this decorated port.
            var unowned = await winner.AppendAsync(new ProviderCommitBatch
            {
                StreamId = batch.StreamId, ExpectedVersion = version,
                Events = batch.Events, Checkpoint = batch.Checkpoint
            }, token);
            Assert.True(unowned.IsFailure);
            Assert.IsType<WorkflowConcurrencyException>(unowned.Error);
            Assert.Contains("authority", unowned.Error.Message, StringComparison.OrdinalIgnoreCase);

            // Hold the live activation before its first append. The other facade
            // must return busy or defer an accepted event before preparing a write.
            loserCall = grantWins ? redrive(loser) : ingress(loser);
            Assert.Same(loserCall, await Task.WhenAny(loser.Ready.Task, loserCall).WaitAsync(timeout, token));
            await loserCall;
            Assert.False(loser.Ready.Task.IsCompleted);
            winner.EnterProvider.SetResult();
            await winnerCall;
            await verifyWinnerSettled();
        }
        catch
        {
            winner.EnterProvider.TrySetCanceled();
            loser.EnterProvider.TrySetCanceled();
            releaseBody();
            _ = await Record.ExceptionAsync(() => Task.WhenAll(winnerCall, loserCall));
            throw;
        }
    }
}
