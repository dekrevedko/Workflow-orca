using System.Diagnostics;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class PostgreSqlSubscriptionCertification
{
    private static readonly DurableSubscription Interest = new("invoices", null, "binding",
        [new("paid", 1, "wire", "payment"), new("reversed", 2, "wire", "reversal")]);

    private static InboxAcceptance Message(string key, DefinitionId? reply = null, bool reverse = false) =>
        new(new()
        {
            EventId = EventId.Create(key), EventName = reverse ? "reversed" : "paid",
            EventContractVersion = reverse ? 2 : 1, PayloadSchemaDigest = "wire",
            Payload = "42"u8.ToArray(), PayloadContentType = "application/json",
            CorrelationId = CorrelationId.Create(key), OccurredAt = DateTimeOffset.UnixEpoch,
            Route = new() { Kind = InboxRouteKinds.Subscriptions, DefinitionId = reply }
        }, key, DateTimeOffset.UnixEpoch);

    private static ProviderCommitBatch Subscriber()
    {
        var template = ProviderNativeFaultCertification.WorkflowBatch();
        var projection = template.ProjectionOperations.Single();
        var snapshot = projection.InstanceSnapshot!;
        var wait = snapshot.ActiveWaits.Single() with { Subscription = Interest, WaitSequence = 9 };
        return template with
        {
            Subscriptions = [Interest], InboxRouteMutations = [], InboxOperations = [], TimerSchedules = [],
            OutboxRecords = [], StartIdempotencyOperations = [],
            ProjectionOperations = [projection with { InstanceSnapshot = snapshot with { ActiveWaits = [wait] } }]
        };
    }

    public static async Task VerifyAsync(IWorkflowEventStore writer, IWorkflowInboxStore reader,
        Action<Func<CancellationToken, ValueTask>?> intercept, Func<Task> waitForBlockedAudience, CancellationToken token)
    {
        var audience = Assert.IsAssignableFrom<ISubscriptionInbox>(reader);
        var projections = Assert.IsAssignableFrom<IWorkflowProjectionStore>(reader);
        var batch = Subscriber();
        var id = batch.StreamId.InstanceId;
        var definition = batch.Checkpoint!.DefinitionId!;
        var activation = new WorkerActivation(WorkerCapabilities.DefinitionKey(definition.Value, 1),
            WorkerCapabilities.ExecutionKey(definition.Value, 1, "plan", "digest"), ["reader"]);
        batch = batch with { Activation = activation };
        var catalog = Assert.IsAssignableFrom<IWorkflowContractCatalog>(reader);
        await catalog.InitializeAsync(token);
        var capabilities = new WorkerCapabilities(catalog.Incarnation, new HashSet<string> { activation.Definition },
            new HashSet<string> { activation.Execution }, new HashSet<string> { "reader" }, new HashSet<string>());
        var backlog = Assert.IsAssignableFrom<IWorkerBacklog>(reader);
        var route = new InboxMatchRequest(id, definition, Interest.Name);
        var empty = Message("empty");
        await projections.ApplyAsync(batch.ProjectionOperations, token);
        Assert.Empty((await audience.AcceptSubscriptionsAsync(empty, 0, token)).DefinitionFanoutTargets);

        await reader.MarkPoisonedAsync(empty.Envelope.EventId, InboxRecordState.Received, "invalid", null, token);
        await reader.RecordHandoffFailureAsync(empty.Envelope.EventId, InboxRecordState.Received, 0, 1,
            DateTimeOffset.UnixEpoch, "invalid", null, token);
        Assert.Equal(1, (await reader.GetByEventIdAsync(empty.Envelope.EventId, token)).Value.Revision);

        var early = Message("early");
        var fanout = new InboxDefinitionFanoutAcceptance(early with
        {
            Envelope = early.Envelope with { Route = new() { Kind = InboxRouteKinds.DefinitionFanout, DefinitionId = definition } }
        }, definition, 1);
        Assert.Single((await reader.AcceptDefinitionFanoutAsync(fanout, token)).DefinitionFanoutTargets);
        var reservation = (await reader.GetAsync(id, early.Envelope.EventId, token)).Value;
        Assert.Null(reservation.BindingDigest);
        Assert.Null((await reader.GetMatchSnapshotAsync(route, token)).PendingEvent);

        // Inject a fault after all membership writes. Retrying from a new
        // connection must still observe an empty audience and the old route.
        intercept(_ => throw new InjectedFailure());
        await Assert.ThrowsAsync<InjectedFailure>(() => writer.AppendAsync(batch, token));
        Assert.Empty((await audience.AcceptSubscriptionsAsync(Message("rollback"), 0, token)).DefinitionFanoutTargets);
        Assert.Equal(reservation.Revision, (await reader.GetAsync(id, early.Envelope.EventId, token)).Value.Revision);

        async Task<InboxAcceptanceCommitResult> RaceAsync(ProviderCommitBatch commit, InboxAcceptance acceptance)
        {
            var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            intercept(async cancellation =>
            {
                staged.SetResult();
                await release.Task.WaitAsync(cancellation);
            });
            var append = writer.AppendAsync(commit, token);
            await Task.WhenAny(append, staged.Task);
            if (append.IsCompleted) Assert.True((await append).IsSuccess);
            var pending = audience.AcceptSubscriptionsAsync(acceptance, 2, token);
            try
            {
                await waitForBlockedAudience();
                Assert.False(pending.IsCompleted);
            }
            finally { release.TrySetResult(); }
            Assert.True((await append).IsSuccess);
            intercept(null);
            return await pending;
        }

        var combined = Message("combined", DefinitionId.New(), true);
        var accepted = await RaceAsync(batch, combined);
        Assert.Equal(id, Assert.Single(accepted.DefinitionFanoutTargets));
        Assert.Equal(InboxRouteKinds.Correlation, accepted.Record!.Route!.Kind);
        Assert.Empty((await audience.AcceptSubscriptionsAsync(empty, 0, token)).DefinitionFanoutTargets);
        var group = Assert.Single(await backlog.ReadBacklogAsync(capabilities, 8, token));
        Assert.Equal(new WorkerBacklog("subscription", activation.Definition, true, 2, DateTimeOffset.UnixEpoch), group);
        var missing = capabilities with { Readers = new HashSet<string>() };
        Assert.Equal(group with { Eligible = false, Key = "" }, Assert.Single(await backlog.ReadBacklogAsync(missing, 0, token)));
        var wait = Assert.Single((await projections.GetAsync(id, token)).Value.ActiveWaits);
        Assert.Equal(9, wait.WaitSequence);
        Assert.Equal(Interest.Members, wait.Subscription!.Members);
        var mismatch = Message("wrong-schema");
        Assert.Empty((await audience.AcceptSubscriptionsAsync(mismatch with
        {
            Envelope = mismatch.Envelope with { PayloadSchemaDigest = "changed" }
        }, 0, token)).DefinitionFanoutTargets);
        var first = await reader.GetMatchSnapshotAsync(route, token);
        Assert.Equal(reservation.AcceptanceSequence, first.PendingEvent!.AcceptanceSequence);
        Assert.Equal(Interest.BindingDigest, first.PendingEvent.BindingDigest);
        Assert.Equal(reservation.Revision + 1, first.PendingEvent.Revision);
        var competing = await audience.AcceptSubscriptionsAsync(Message("reply-only", definition), 1, token);
        Assert.Empty(competing.DefinitionFanoutTargets);
        Assert.NotNull(competing.Record!.Route);

        var next = new ProviderCommitBatch { StreamId = batch.StreamId, ExpectedVersion = batch.Checkpoint.StreamVersion };
        var apply = next with
        {
            InboxRouteMutations = first.RouteRevisions.Select(r => new InboxRouteMutation(r.Route, r.Revision)).ToArray(),
            InboxOperations = [new(early.Envelope.EventId, InboxRecordState.Applied)
            {
                ExpectedState = InboxRecordState.Received, TargetInstanceId = id,
                MatchedWaitId = wait.WaitId, MatchedWaitSequence = wait.WaitSequence
            }]
        };
        Assert.True((await writer.AppendAsync(apply, token)).IsSuccess);
        Assert.True((await writer.AppendAsync(apply, token)).IsFailure);
        var second = (await reader.GetMatchSnapshotAsync(route, token)).PendingEvent!;
        Assert.Equal(combined.Envelope.EventId, second.EventId);
        Assert.NotEqual(second.AcceptanceSequence, accepted.Record.AcceptanceSequence);
        await reader.RecordHandoffFailureAsync(new InboxRecordIdentity(second.EventId, id),
            InboxRecordState.Received, 0, 3, DateTimeOffset.UnixEpoch, "transient", null, token);
        Assert.Single(await reader.ListHandoffRetriesAsync(DateTimeOffset.UtcNow, 8, token));
        var terminal = await RaceAsync(next with
        {
            InboxTargetPoisonOperations = [new(id, "terminal")]
        }, Message("excluded"));
        Assert.Empty(terminal.DefinitionFanoutTargets);
        Assert.Empty(await backlog.ReadBacklogAsync(capabilities, 8, token));
        var applied = (await reader.GetAsync(id, early.Envelope.EventId, token)).Value;
        Assert.Equal(InboxRecordState.Applied, applied.State);
        Assert.Equal(wait.WaitId, applied.MatchedWaitId);
        Assert.Equal(wait.WaitSequence, applied.MatchedWaitSequence);
        var poison = Assert.Single(await reader.ListDefinitionFanoutTargetsAsync(second.EventId, token));
        Assert.Equal(InboxRecordState.Poisoned, poison.State);
        Assert.Equal(1, poison.HandoffFailureCount);
        Assert.Equal(second.Revision + 2, poison.Revision);
        Assert.Equal(second.AcceptanceSequence, poison.AcceptanceSequence);
        Assert.Equal(0, poison.Generation);
        Assert.NotNull(poison.FirstFailureAt);
        Assert.True(poison.LastFailureAt >= poison.FirstFailureAt);
        var root = (await reader.GetByEventIdAsync(second.EventId, token)).Value;
        Assert.Equal(InboxRecordState.Received, root.State);
        Assert.Equal(0, root.HandoffFailureCount);
        Assert.Equal(InboxAcceptanceCommitDisposition.Duplicate,
            (await audience.AcceptSubscriptionsAsync(combined, 0, token)).Disposition);
        Assert.Equal(InboxAcceptanceCommitDisposition.Conflict,
            (await audience.AcceptSubscriptionsAsync(combined with { EnvelopeFingerprint = "changed" }, 0, token)).Disposition);

        var filtered = Subscriber() with { Subscriptions = [Interest with { Correlation = "invoice-7" }] };
        Assert.True((await writer.AppendAsync(filtered, token)).IsSuccess);
        Assert.Empty((await audience.AcceptSubscriptionsAsync(Message("invoice-8"), 0, token)).DefinitionFanoutTargets);
        Assert.Equal(filtered.StreamId.InstanceId,
            Assert.Single((await audience.AcceptSubscriptionsAsync(Message("invoice-7"), 1, token)).DefinitionFanoutTargets));
    }

    public static async Task LimitsAsync(IWorkflowEventStore writer, IWorkflowInboxStore reader,
        Action<string> output, CancellationToken token, IWorkflowInboxStore? staging = null,
        Func<ProviderCommitBatch, Task>? appendStaged = null, Func<Task>? commitStaged = null)
    {
        var audience = Assert.IsAssignableFrom<ISubscriptionInbox>(staging ?? reader);
        async Task AppendAsync(ProviderCommitBatch batch)
        {
            if (appendStaged is null) Assert.True((await writer.AppendAsync(batch, token)).IsSuccess);
            else await appendStaged(batch);
        }
        var batch = Subscriber();
        await AppendAsync(batch);
        var id = batch.StreamId.InstanceId;
        var watch = Stopwatch.StartNew();
        var first = Message("first");
        var accepted = await audience.AcceptSubscriptionsAsync(first, 1, token);
        output($"One cold acceptance {watch.Elapsed.TotalMilliseconds:F2} ms");
        for (var i = 1; i < 1024; i++)
            Assert.Single((await audience.AcceptSubscriptionsAsync(Message($"fill-{i}"), 1, token)).DefinitionFanoutTargets);
        output($"1024 single-target acceptances {watch.Elapsed.TotalMilliseconds:F2} ms");
        Assert.Equal(InboxAcceptanceCommitDisposition.Duplicate,
            (await audience.AcceptSubscriptionsAsync(first, 0, token)).Disposition);
        var extra = Message("backpressure");
        await Assert.ThrowsAsync<InvalidOperationException>(() => audience.AcceptSubscriptionsAsync(extra, 1, token));
        Assert.False((await (staging ?? reader).GetByEventIdAsync(extra.Envelope.EventId, token)).HasValue);
        await (staging ?? reader).MarkPoisonedAsync(new InboxRecordIdentity(first.Envelope.EventId, id),
            InboxRecordState.Received, "poison", null, token);
        Assert.Equal(id, Assert.Single((await audience.AcceptSubscriptionsAsync(extra, 1, token)).DefinitionFanoutTargets));

        await Parallel.ForEachAsync(Enumerable.Range(0, 1023), new ParallelOptions
        {
            MaxDegreeOfParallelism = 8, CancellationToken = token
        }, async (_, _) => await AppendAsync(Subscriber()));
        if (commitStaged is not null)
        {
            await commitStaged();
            audience = Assert.IsAssignableFrom<ISubscriptionInbox>(reader);
        }
        var limited = Message("overflow", DefinitionId.New());
        Assert.Equal(InboxAcceptanceCommitDisposition.FanoutLimitExceeded,
            (await audience.AcceptSubscriptionsAsync(limited, 2048, token)).Disposition);
        Assert.False((await reader.GetByEventIdAsync(limited.Envelope.EventId, token)).HasValue);
        var full = Message("audience");
        await Assert.ThrowsAsync<InvalidOperationException>(() => audience.AcceptSubscriptionsAsync(full, 1024, token));
        Assert.False((await reader.GetByEventIdAsync(full.Envelope.EventId, token)).HasValue);
        await reader.MarkPoisonedAsync(new InboxRecordIdentity(extra.Envelope.EventId, id),
            InboxRecordState.Received, "poison", null, token);

        watch.Restart();
        var results = await Task.WhenAll(audience.AcceptSubscriptionsAsync(full, 1024, token),
            Assert.IsAssignableFrom<ISubscriptionInbox>(writer).AcceptSubscriptionsAsync(full, 1024, token));
        output($"1024 targets, one acceptance plus one racing duplicate {watch.Elapsed.TotalMilliseconds:F2} ms");
        Assert.Single(results, r => r.Disposition == InboxAcceptanceCommitDisposition.Accepted);
        Assert.Single(results, r => r.Disposition == InboxAcceptanceCommitDisposition.Duplicate);
        Assert.All(results, r => Assert.Equal(1024, r.DefinitionFanoutTargets.Count));
        watch.Restart();
        var rows = await reader.ListDefinitionFanoutTargetsAsync(full.Envelope.EventId, token);
        output($"1024 targets, one retained read {watch.Elapsed.TotalMilliseconds:F2} ms");
        Assert.Equal(1024, rows.Select(r => r.AcceptanceSequence).Distinct().Count());
        Assert.Equal(id, Assert.Single(accepted.DefinitionFanoutTargets));
    }

    public static async Task VerifyReservationReleaseAsync(IWorkflowEventStore writer,
        IWorkflowInboxStore reader, CancellationToken token)
    {
        var subscriber = Subscriber();
        var id = subscriber.StreamId.InstanceId;
        var definition = subscriber.Checkpoint!.DefinitionId!;
        await Assert.IsAssignableFrom<IWorkflowProjectionStore>(writer).ApplyAsync(subscriber.ProjectionOperations, token);

        InboxDefinitionFanoutAcceptance Fanout(string key, bool ordinary)
        {
            var message = Message(key);
            return new(message with
            {
                Envelope = message.Envelope with
                {
                    EventName = ordinary ? "unrelated" : "paid",
                    Route = new() { Kind = InboxRouteKinds.DefinitionFanout, DefinitionId = definition }
                }
            }, definition, 1);
        }

        // 1,023 copies will be assigned to the subscription and one will
        // remain ordinary. A direct receipt never reserves a shared slot.
        var direct = Message("direct");
        Assert.Equal(InboxAcceptanceCommitDisposition.Accepted, (await reader.AcceptAsync(direct with
        {
            Envelope = direct.Envelope with { Route = new() { Kind = InboxRouteKinds.Direct, InstanceId = id } }
        }, token)).Disposition);
        for (var i = 0; i < 1024; i++)
            Assert.Single((await reader.AcceptDefinitionFanoutAsync(Fanout($"early-{i}", i == 0), token))
                .DefinitionFanoutTargets);
        var overflow = Fanout("pre-init-overflow", true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.AcceptDefinitionFanoutAsync(overflow, token));
        Assert.False((await reader.GetByEventIdAsync(overflow.Acceptance.Envelope.EventId, token)).HasValue);

        Assert.True((await writer.AppendAsync(subscriber, token)).IsSuccess);
        var combined = Message("combined-via-public-store", DefinitionId.New());
        var result = await reader.AcceptAsync(combined, token);
        Assert.Equal(id, Assert.Single(result.DefinitionFanoutTargets));
        Assert.Equal(InboxRouteKinds.Correlation, result.Record!.Route!.Kind);
        Assert.Equal(InboxRouteKinds.SubscriptionTarget,
            Assert.Single(await reader.ListDefinitionFanoutTargetsAsync(combined.Envelope.EventId, token)).Route!.Kind);
        Assert.Equal(InboxRouteKinds.DefinitionFanoutTarget,
            (await reader.GetAsync(id, EventId.Create("early-0"), token)).Value.Route!.Kind);

        // The shared queue is full again. Ordinary fanout remains independent
        // both for the retried event and a new event after the checkpoint.
        Assert.Single((await reader.AcceptDefinitionFanoutAsync(overflow, token)).DefinitionFanoutTargets);
        Assert.Single((await reader.AcceptDefinitionFanoutAsync(Fanout("ordinary", true), token)).DefinitionFanoutTargets);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.AcceptAsync(Message("full"), token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reader.AcceptDefinitionFanoutAsync(Fanout("full-fanout", false), token));
    }

    private sealed class InjectedFailure : Exception;
}
