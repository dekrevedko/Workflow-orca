using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryDeadLetterTests
{
    [Fact]
    [Trait("AC", "AC-665")]
    [Trait("AC", "AC-666")]
    [Trait("AC", "AC-667")]
    [Trait("AC", "AC-669")]
    public Task IndependentDeliveries() =>
        DeadLetterCertification.VerifyAsync(new ServiceCollection().AddOrcaCoreInMemoryDurableProvider(), null);

    [Fact]
    [Trait("AC", "AC-666")]
    public Task CapacityAndCancellation() => DeadLetterCertification.FullTargetAsync();

    [Fact]
    [Trait("AC", "AC-668")]
    [Trait("AC", "AC-670")]
    public Task Publication() =>
        DeadLetterCertification.PublicationAsync(new ServiceCollection().AddOrcaCoreInMemoryDurableProvider(), null);
}

public static class DeadLetterCertification
{
    private static readonly WorkflowEventContract<int> Payment =
        WorkflowEventContract<int>.Create(EventName.Create("paid"), EventContractVersion.Initial);
    private static readonly WorkflowSubscription<int> Interest =
        WorkflowSubscription<int>.For(EventName.Create("audit"), Payment);
    private static readonly CorrelationId Invoice = CorrelationId.Create("invoice-19");

    private sealed class Operator : IDeadLetterAuthorization
    {
        internal DeadLetterPermission Permissions { get; set; } = DeadLetterPermission.Metadata |
            DeadLetterPermission.Protected | DeadLetterPermission.Resolve | DeadLetterPermission.Redrive;
        internal Guid? Scope { get; set; }
        internal string Actor { get; set; } = "operator-one";
        internal DeadLetterResendEvidence? Evidence { get; set; }

        public ValueTask<DeadLetterAccess?> AuthorizeAsync(Guid store, DeadLetterPermission permission,
            Guid? episodeId, CancellationToken token) =>
            ValueTask.FromResult<DeadLetterAccess?>(new(Scope ?? store, Actor, Permissions, Evidence));
    }

    private static async Task<ServiceProvider> OpenAsync(IServiceCollection services, Type? providerType,
        Operator actor, CancellationToken token)
    {
        services.AddSingleton<IDeadLetterAuthorization>(actor);
        services.AddOrcaCoreEventReader(Payment);
        services.AddOrcaCoreDurableEngine(TypedSubscriptionCertification.Options());
        var provider = services.BuildServiceProvider();
        if (providerType is not null)
            await provider.GetServices<IHostedService>().Single(s => s.GetType().Assembly == providerType.Assembly)
                .StartAsync(token);
        return provider;
    }

    private static DeadLetterCommand Command(DeadLetter item) => new(Guid.NewGuid(), item.Store, item.Id,
        item.DeliveryId, item.Generation, item.Revision, "Reconciled against the independent payment ledger");

    private static WorkflowInboundEvent<int> Message(string id, WorkflowEventRoute route) =>
        WorkflowInboundEvent<int>.Create(Payment, EventId.Create(id), Invoice, null, DateTimeOffset.UtcNow, route, 19);

    private static async Task StoreAsync(IWorkflowInboxStore inbox, WorkflowInboundEvent<int> message, CancellationToken ct)
    {
        var input = DurableInboundEventNormalizer.Normalize(message);
        var accepted = await inbox.AcceptAsync(new(input.Envelope, input.Fingerprint, DateTimeOffset.UtcNow), ct);
        Assert.Equal(InboxAcceptanceCommitDisposition.Accepted, accepted.Disposition);
    }

    public static async Task VerifyAsync(IServiceCollection services, Type? providerType,
        Func<IServiceCollection>? replacement = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var actor = new Operator();
        await using var first = await OpenAsync(services, providerType, actor, ct);
        var registry = first.GetRequiredService<IWorkflowDefinitionRegistry>();
        var inbox = first.GetRequiredService<IWorkflowInboxStore>();
        var projections = first.GetRequiredService<IWorkflowProjectionStore>();
        var admin = first.GetRequiredService<IWorkflowDeadLetterStore>();
        var ingress = first.GetRequiredService<IWorkflowEventIngress>();
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x)
            .Subscribe(Interest).Wait(Interest).End(s => s.Value).Build();
        var handle = registry.Register(flow).GetHandleOrThrow();
        async Task<WorkflowInstanceHandle<int>> Start(int n) =>
            (await handle.StartOrGetAsync(n, StartIdempotencyKey.Create($"payment-{n}"), ct)).GetHandleOrThrow();
        var audit = await Start(1);
        var sibling = await Start(2);
        var combined = Message("combined", new WorkflowEventRoute.Subscriptions(DefinitionId.New()));
        await StoreAsync(inbox, combined, ct);
        var copy = (await inbox.GetAsync(audit.InstanceId, combined.EventId, ct)).Value;
        var key = new InboxRecordIdentity(combined.EventId, audit.InstanceId);
        await inbox.RecordHandoffFailureAsync(key, InboxRecordState.Received, 0, 1, DateTimeOffset.UtcNow,
            "failed-reader", "protected detail", ct);
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(combined, ct));
        Assert.Equal(InboxRecordState.Applied, (await inbox.GetAsync(sibling.InstanceId, combined.EventId, ct)).Value.State);
        Assert.Equal(InboxRecordState.Poisoned, (await inbox.GetAsync(audit.InstanceId, combined.EventId, ct)).Value.State);
        var late = await Start(3);

        var failed = Assert.Single((await admin.QueryAsync(new(EventId: "combined"), ct)).Items);
        Assert.Equal(1, failed.Failures);
        Assert.Equal(audit.InstanceId.Value, failed.Target);
        Assert.Null(failed.Payload);
        Assert.Null(failed.Detail);
        Assert.False(failed.ClosureOnly);
        var sensitive = await admin.GetAsync(failed.Id, true, ct);
        Assert.Equal("protected detail", sensitive!.Detail);
        Assert.Equal(copy.Envelope!.Payload, sensitive.Payload);
        var request = Command(failed);

        // The reply has no owner. Disposing of it must leave all observers alone.
        await inbox.MarkPoisonedAsync(combined.EventId, InboxRecordState.Received, "unbound", null, ct);
        var page = await admin.QueryAsync(new(1, EventId: "combined"), ct);
        Assert.NotNull(page.NextCursor);
        var next = await admin.QueryAsync(new(1, Cursor: page.NextCursor, EventId: "combined"), ct);
        Assert.NotEqual(Assert.Single(page.Items).Id, Assert.Single(next.Items).Id);
        Assert.Null(next.NextCursor);
        var reply = Assert.Single(page.Items.Concat(next.Items), item => item.Target is null);
        Assert.True(reply.ClosureOnly);
        var random = InstanceId.Parse(Guid.CreateVersion7().ToString());
        foreach (var state in new[] { InboxRecordState.Received, InboxRecordState.Applied })
        {
            var blind = new ProviderCommitBatch
            {
                StreamId = new(random), ExpectedVersion = StreamVersion.Empty,
                InboxOperations = [new(combined.EventId, state) { TargetInstanceId = random }]
            };
            var attempted = await first.GetRequiredService<IWorkflowEventStore>().AppendAsync(blind, ct);
            Assert.True(attempted.IsFailure);
            Assert.Equal(InboxRecordState.Poisoned, (await inbox.GetByEventIdAsync(combined.EventId, ct)).Value.State);
        }
        Assert.Equal(DeadLetterOutcome.Ineligible, (await admin.RedriveAsync(Command(reply), ct)).Outcome);
        Assert.Equal(DeadLetterOutcome.Resolved, (await admin.ResolveAsync(Command(reply), ct)).Outcome);
        Assert.Equal(InboxRecordState.Poisoned, (await inbox.GetByEventIdAsync(combined.EventId, ct)).Value.State);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            admin.QueryAsync(new(1, Cursor: page.NextCursor + "x", EventId: "combined"), ct));
        actor.Scope = Guid.NewGuid();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.GetAsync(failed.Id, false, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            admin.QueryAsync(new(1, Cursor: page.NextCursor, EventId: "combined"), ct));
        actor.Scope = null;
        var all = actor.Permissions;
        actor.Permissions = DeadLetterPermission.Metadata;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.GetAsync(failed.Id, true, ct));
        Assert.Equal(DeadLetterOutcome.Denied, (await admin.RedriveAsync(request, ct)).Outcome);
        actor.Permissions = all;
        Assert.Equal(DeadLetterOutcome.Denied, (await admin.RedriveAsync(request with { Store = Guid.NewGuid() }, ct)).Outcome);

        await using var other = replacement is null ? null : await OpenAsync(replacement(), providerType, actor, ct);
        var peer = other?.GetRequiredService<IWorkflowDeadLetterStore>() ?? admin;
        var commands = await Task.WhenAll(admin.RedriveAsync(request, ct), peer.RedriveAsync(request, ct));
        Assert.Equal(commands[0], commands[1]);
        Assert.Equal(DeadLetterOutcome.Redriven, commands[0].Outcome);
        actor.Permissions = DeadLetterPermission.Metadata;
        Assert.Equal(DeadLetterOutcome.Denied, (await peer.RedriveAsync(request, ct)).Outcome);
        actor.Permissions = all;
        actor.Actor = "operator-two";
        Assert.Equal(DeadLetterOutcome.Conflict, (await peer.RedriveAsync(request, ct)).Outcome);
        actor.Actor = "operator-one";
        Assert.Equal(DeadLetterOutcome.Conflict, (await peer.ResolveAsync(request, ct)).Outcome);
        Assert.Equal(DeadLetterOutcome.Conflict, (await peer.RedriveAsync(request with { Reason = "changed" }, ct)).Outcome);
        Assert.Equal(DeadLetterOutcome.Conflict, (await peer.ResolveAsync(Command(failed), ct)).Outcome);
        var repaired = (await inbox.GetAsync(audit.InstanceId, combined.EventId, ct)).Value;
        Assert.Equal(copy.AcceptanceSequence, repaired.AcceptanceSequence);
        Assert.Equal(1, repaired.Generation);
        Assert.Equal(0, repaired.HandoffFailureCount);
        await inbox.MarkPoisonedAsync(key, InboxRecordState.Received, "blind", null, ct);
        using (new InboxFailureScope(copy))
            await inbox.RecordHandoffFailureAsync(key, InboxRecordState.Received, 0, 1, DateTimeOffset.UtcNow, "stale", null, ct);
        Assert.Equal(InboxRecordState.Received, (await inbox.GetAsync(audit.InstanceId, combined.EventId, ct)).Value.State);
        using (new InboxFailureScope(repaired))
            await inbox.RecordHandoffFailureAsync(key, InboxRecordState.Received, 0, 1, DateTimeOffset.UtcNow, "again", null, ct);
        var another = Assert.Single((await peer.QueryAsync(new(Status: DeadLetterStatus.Open), ct)).Items);
        Assert.NotEqual(failed.Id, another.Id);
        Assert.Equal(failed.DeliveryId, another.DeliveryId);
        Assert.Equal(1, another.Generation);
        Assert.Equal(DeadLetterOutcome.Redriven, (await peer.RedriveAsync(Command(another), ct)).Outcome);
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(combined, ct));
        Assert.Equal(InboxRecordState.Applied, (await inbox.GetAsync(audit.InstanceId, combined.EventId, ct)).Value.State);
        Assert.Single((await late.GetSnapshotAsync(ct)).ActiveWaits);
        Assert.Equal(2, (await inbox.ListDefinitionFanoutTargetsAsync(combined.EventId, ct)).Count);
        Assert.Equal(commands[0], await peer.RedriveAsync(request, ct));

        // Keep the exact original exclusive occurrence through poison, then let a different payment win.
        var direct = registry.Register(Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(x => x).Wait(Payment, _ => Invoice).Wait(Payment, _ => Invoice).End(s => s.Value).Build())
            .GetHandleOrThrow();
        var recipient = (await direct.StartOrGetAsync(7, StartIdempotencyKey.Create("direct"), ct)).GetHandleOrThrow();
        var earlier = Message("earlier", new WorkflowEventRoute.Direct(recipient.InstanceId));
        await StoreAsync(inbox, earlier, ct);
        var original = Message("exclusive", new WorkflowEventRoute.Direct(recipient.InstanceId));
        await StoreAsync(inbox, original, ct);
        var candidate = (await inbox.GetByEventIdAsync(original.EventId, ct)).Value;
        var snapshot = (await projections.GetAsync(recipient.InstanceId, ct)).Value;
        var wait = Assert.Single(snapshot.ActiveWaits);
        using (new InboxFailureScope(candidate, snapshot, wait))
            await inbox.RecordHandoffFailureAsync(new InboxRecordIdentity(original.EventId, recipient.InstanceId),
                InboxRecordState.Received, 0, 1, DateTimeOffset.UtcNow, "failed", null, ct);
        var pinned = (await inbox.GetByEventIdAsync(original.EventId, ct)).Value;
        Assert.Equal(wait.WaitId, pinned.MatchedWaitId);
        var episode = Assert.Single((await peer.QueryAsync(new(EventId: "exclusive"), ct)).Items);
        Assert.Equal(DeadLetterOutcome.Redriven, (await peer.RedriveAsync(Command(episode), ct)).Outcome);
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(earlier, ct));
        var retired = (await inbox.GetByEventIdAsync(original.EventId, ct)).Value;
        Assert.Equal(InboxRecordState.Poisoned, retired.State);
        Assert.Equal(1, retired.Generation);
        Assert.NotEqual(wait.WaitId, Assert.Single((await recipient.GetSnapshotAsync(ct)).ActiveWaits).WaitId);
        var closure = Assert.Single((await admin.QueryAsync(new(Status: DeadLetterStatus.Open, EventId: "exclusive"), ct)).Items);
        Assert.True(closure.ClosureOnly);
        Assert.Equal(DeadLetterOutcome.Ineligible, (await peer.RedriveAsync(Command(closure), ct)).Outcome);
        var race = await Task.WhenAll(peer.ResolveAsync(Command(closure), ct), admin.ResolveAsync(Command(closure), ct));
        Assert.Single(race, item => item.Outcome == DeadLetterOutcome.Resolved);
        Assert.Single(race, item => item.Outcome == DeadLetterOutcome.Conflict);

        // An unrelated start may acquire its key after an inbox handoff exhausts its budget.
        // Its binding invalidates an older inspection even though the poison itself is unchanged.
        const string startKey = "separate-start";
        var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var definition = DefinitionId.New();
        byte[] input = "37"u8.ToArray();
        var fingerprint = Convert.ToHexString(SHA256.HashData(input));
        var start = StartOrDeliverInboxCertification.Envelope(EventId.Create("unbound-start"), definition,
            DefinitionVersion.Initial, startKey, input, "19"u8.ToArray());
        var initial = StartOrDeliverInboxCertification.Acceptance(start, "binding", fingerprint);
        Assert.Equal(InboxAcceptanceCommitDisposition.Accepted,
            (await inbox.AcceptStartOrDeliverAsync(initial, ct)).Disposition);
        await inbox.RecordHandoffFailureAsync(start.EventId, InboxRecordState.Received, 0, 1,
            DateTimeOffset.UtcNow, "retry-limit", null, ct);
        var previous = Assert.Single((await admin.QueryAsync(new(EventId: start.EventId.Value), ct)).Items);
        var applied = await first.GetRequiredService<IWorkflowEventStore>().AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(id), ExpectedVersion = StreamVersion.Empty, StartIdempotencyOperations =
            [
                new(startKey, id, definition, DefinitionVersion.Initial, "plan", fingerprint)
                    { InputSchemaDigest = start.Route.WorkflowInputSchemaDigest }
            ]
        }, ct);
        Assert.True(applied.IsSuccess);
        Assert.Equal(DeadLetterOutcome.Conflict, (await peer.ResolveAsync(Command(previous), ct)).Outcome);
        var fresh = await peer.GetAsync(previous.Id, false, ct);
        Assert.True(fresh!.Revision > previous.Revision);
        Assert.Equal(DeadLetterOutcome.Resolved, (await admin.ResolveAsync(Command(fresh), ct)).Outcome);
        Assert.Equal(id, (await inbox.GetStartIntentAsync(startKey, ct)).Value.InstanceId);
        Assert.Equal(InboxRecordState.Poisoned, (await inbox.GetByEventIdAsync(start.EventId, ct)).Value.State);

        // A second delivery can reject the same still-pending start after the first exhausted its budget.
        const string shared = "shared-start";
        var exhausted = EventId.Create("exhausted-start");
        var rejected = EventId.Create("rejected-start");
        foreach (var eventId in new[] { exhausted, rejected })
        {
            var envelope = StartOrDeliverInboxCertification.Envelope(eventId, definition,
                DefinitionVersion.Initial, shared, input, "19"u8.ToArray());
            var acceptance = StartOrDeliverInboxCertification.Acceptance(envelope, "binding", fingerprint);
            Assert.Equal(InboxAcceptanceCommitDisposition.Accepted,
                (await inbox.AcceptStartOrDeliverAsync(acceptance, ct)).Disposition);
        }
        await inbox.RecordHandoffFailureAsync(exhausted, InboxRecordState.Received, 0, 1,
            DateTimeOffset.UtcNow, "retry-limit", null, ct);
        var prior = Assert.Single((await admin.QueryAsync(new(EventId: exhausted.Value), ct)).Items);
        await inbox.MarkPoisonedAsync(rejected, InboxRecordState.Received, "rejected", null, ct);
        Assert.Equal(InboxStartIntentState.Poisoned, (await inbox.GetStartIntentAsync(shared, ct)).Value.State);
        Assert.Equal(DeadLetterOutcome.Conflict, (await peer.ResolveAsync(Command(prior), ct)).Outcome);
        Assert.True((await admin.GetAsync(prior.Id, false, ct))!.Revision > prior.Revision);
        Assert.Single((await peer.QueryAsync(new(EventId: rejected.Value), ct)).Items);
        await TimeoutWithoutAnotherWaitAsync(first, ct);
    }

    private static async Task TimeoutWithoutAnotherWaitAsync(IServiceProvider services, CancellationToken ct)
    {
        var handle = services.GetRequiredService<IWorkflowDefinitionRegistry>().Register(
            Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x)
                .Wait(Payment, _ => Invoice, TimeSpan.FromMinutes(5)).End(s => s.Value).Build()).GetHandleOrThrow();
        var instance = (await handle.StartOrGetAsync(42, StartIdempotencyKey.Create("expiring"), ct)).GetHandleOrThrow();
        var inbox = services.GetRequiredService<IWorkflowInboxStore>();
        var admin = services.GetRequiredService<IWorkflowDeadLetterStore>();
        var snapshot = (await services.GetRequiredService<IWorkflowProjectionStore>().GetAsync(instance.InstanceId, ct)).Value;
        var wait = Assert.Single(snapshot.ActiveWaits);
        async Task<DeadLetter> FailAsync(string name)
        {
            var message = Message(name, new WorkflowEventRoute.Direct(instance.InstanceId));
            await StoreAsync(inbox, message, ct);
            var row = (await inbox.GetByEventIdAsync(message.EventId, ct)).Value;
            using (new InboxFailureScope(row, snapshot, wait))
                await inbox.RecordHandoffFailureAsync(new InboxRecordIdentity(message.EventId, instance.InstanceId),
                    InboxRecordState.Received, 0, 1, DateTimeOffset.UtcNow, "failed", null, ct);
            return Assert.Single((await admin.QueryAsync(new(EventId: name), ct)).Items);
        }

        var first = await FailAsync("before-deadline");
        var second = await FailAsync("after-deadline");
        Assert.Equal(DeadLetterOutcome.Redriven, (await admin.RedriveAsync(Command(first), ct)).Outcome);
        var scheduler = services.GetRequiredService<ITimerScheduler>();
        var clock = ((IFencedTimerScheduler)scheduler).InstanceAuthorityClock;
        var previous = clock.TestUtcNow;
        var now = DateTimeOffset.UtcNow.AddMinutes(6);
        clock.TestUtcNow = () => now;
        try
        {
            // The wait still exists, but provider time has passed its persisted timer.
            Assert.Equal(DeadLetterOutcome.Ineligible, (await admin.RedriveAsync(Command(second), ct)).Outcome);
            var due = Assert.Single(await DurableTimerDelivery.ClaimAsync(scheduler, 10, TimeSpan.FromMinutes(1), ct));
            Assert.Equal(instance.InstanceId, due.Command.InstanceId);
            var processor = services.GetRequiredService<DurableCommandProcessor>();
            Assert.Equal(DurableCommandOutcome.Committed, (await processor.ProcessAsync(due.Command, ct)).Outcome);
            Assert.True(await due.CompleteAsync(ct));
            var retired = Assert.Single((await admin.QueryAsync(new(Status: DeadLetterStatus.Open,
                EventId: first.EventId), ct)).Items);
            Assert.True(retired.ClosureOnly);
            Assert.Equal(1, retired.Generation);
            Assert.Equal(first.DeliveryId, retired.DeliveryId);
            Assert.Equal(DeadLetterOutcome.Ineligible, (await admin.RedriveAsync(Command(retired), ct)).Outcome);
            Assert.Equal(InboxRecordState.Poisoned, (await inbox.GetByEventIdAsync(EventId.Create(first.EventId), ct)).Value.State);
        }
        finally { clock.TestUtcNow = previous; }
    }

    internal static async Task FullTargetAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OpenAsync(new ServiceCollection().AddOrcaCoreInMemoryDurableProvider(),
            null, new Operator(), ct);
        var admin = host.GetRequiredService<IWorkflowDeadLetterStore>();
        var inbox = host.GetRequiredService<IWorkflowInboxStore>();
        var handle = host.GetRequiredService<IWorkflowDefinitionRegistry>().Register(
            Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x)
                .Subscribe(Interest).Wait(Interest).End(s => s.Value).Build()).GetHandleOrThrow();
        var instance = (await handle.StartOrGetAsync(1, StartIdempotencyKey.Create("bounded"), ct)).GetHandleOrThrow();
        var failed = Message("first", new WorkflowEventRoute.Subscriptions());
        await StoreAsync(inbox, failed, ct);
        var target = new InboxRecordIdentity(failed.EventId, instance.InstanceId);
        await inbox.MarkPoisonedAsync(target, InboxRecordState.Received, "permanent", null, ct);
        var episode = Assert.Single((await admin.QueryAsync(new(), ct)).Items);
        var full = Command(episode);
        for (var i = 0; i < 1024; ++i)
            await StoreAsync(inbox, Message($"queued-{i}", new WorkflowEventRoute.Subscriptions()), ct);
        Assert.Equal(DeadLetterOutcome.Full, (await admin.RedriveAsync(full, ct)).Outcome);
        await inbox.MarkPoisonedAsync(new InboxRecordIdentity(EventId.Create("queued-0"), instance.InstanceId),
            InboxRecordState.Received, "full", null, ct);
        Assert.Equal(DeadLetterOutcome.Full, (await admin.RedriveAsync(full, ct)).Outcome);
        Assert.Equal(DeadLetterOutcome.Redriven, (await admin.RedriveAsync(Command(episode), ct)).Outcome);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StoreAsync(inbox, Message("too-many", new WorkflowEventRoute.Subscriptions()), ct));
        Assert.Equal(WorkflowCancellationRequestStatus.Requested, await instance.RequestCancellationAsync(ct));
        _ = await instance.TerminateAsync(ct);
        Assert.Empty(await inbox.ListReceivedAsync(0, 100, ct));
        var current = Assert.Single((await admin.QueryAsync(new(Status: DeadLetterStatus.Open, EventId: "first"), ct)).Items);
        Assert.True(current.ClosureOnly);
        Assert.Equal(1, current.Generation);
        Assert.Equal(DeadLetterOutcome.Ineligible, (await admin.RedriveAsync(Command(current), ct)).Outcome);
        Assert.Equal(100, (await admin.QueryAsync(new(100), ct)).Items.Count);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.QueryAsync(new(101), ct));
    }

    public static async Task PublicationAsync(IServiceCollection services, Type? providerType)
    {
        var ct = TestContext.Current.CancellationToken;
        var actor = new Operator();
        await using var host = await OpenAsync(services, providerType, actor, ct);
        var events = host.GetRequiredService<IWorkflowEventStore>();
        var admin = host.GetRequiredService<IWorkflowDeadLetterStore>();
        var outbox = host.GetRequiredService<IWorkflowOutboxStore>();
        var guard = (IExternalDispatchGuard)events;
        var catalog = (IWorkflowContractCatalog)events;
        var now = DateTimeOffset.UtcNow;
        var key = WorkerCapabilities.WriterKey("paid", 1, "wire");
        const string destination = "billing.v1";
        var empty = new HashSet<string>();
        var scope = new WorkerCapabilities(catalog.Incarnation, empty, empty, empty, new HashSet<string> { key })
            { Destination = destination };
        byte[] bytes = "payment"u8.ToArray();
        var publication = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.WorkflowEvent, bytes)
        {
            WorkerEnqueuedAt = now, WorkerWriterKey = key, EventIdentity = "payment", EventVersion = 1,
            ContentDigest = Convert.ToHexStringLower(SHA256.HashData(bytes)), Destination = destination, FailureLimit = 1
        };
        var batch = new ProviderCommitBatch
        {
            StreamId = new WorkflowStreamId(InstanceId.Parse(Guid.NewGuid().ToString())),
            ExpectedVersion = StreamVersion.Empty, OutboxRecords = [publication]
        };
        Assert.True((await events.AppendAsync(batch, ct)).IsSuccess);
        var request = new OutboxClaimRequest(1, now, TimeSpan.FromMinutes(1)) { Capabilities = scope };
        using var authority = new WorkerSettlement(scope);
        var attempt = Assert.Single(await outbox.ClaimAsync(request, ct));
        Assert.True(await guard.BeginSendAsync(attempt, destination, ct));
        Assert.False(await guard.BeginSendAsync(attempt, destination, ct));
        Assert.True(await outbox.ReleaseAsync(attempt.OutboxRecordId, attempt.DispatchAttempt, ct));
        Assert.Empty((await admin.QueryAsync(new(), ct)).Items);
        var second = Assert.Single(await outbox.ClaimAsync(request, ct));
        Assert.True(await guard.BeginSendAsync(second, destination, ct));
        Assert.True(await outbox.MarkAsync(second.OutboxRecordId, second.DispatchAttempt, OutboxRecordState.Retryable, ct));
        Assert.Empty(await outbox.ClaimAsync(request, ct));
        var failed = Assert.Single((await admin.QueryAsync(new(Direction: DeadLetterDirection.Outbox), ct)).Items);
        Assert.Equal(1, failed.Failures);
        Assert.True(failed.MayHaveSent);
        Assert.Equal(DeadLetterOutcome.Unsafe, (await admin.RedriveAsync(Command(failed), ct)).Outcome);
        actor.Evidence = new(failed.Id, destination, "ledger:paid", DateTimeOffset.UtcNow.AddHours(1), true, false, false);
        Assert.Equal(DeadLetterOutcome.Redriven, (await admin.RedriveAsync(Command(failed), ct)).Outcome);
        Assert.Empty(await outbox.ClaimAsync(request with { Capabilities = scope with { Destination = "other" } }, ct));
        var resend = Assert.Single(await outbox.ClaimAsync(request, ct));
        using (new WorkerSettlement(null))
        {
            Assert.False(await outbox.ReleaseAsync(resend.OutboxRecordId, resend.DispatchAttempt, ct));
            Assert.False(await guard.BeginSendAsync(resend, destination, ct));
        }
        using (new WorkerSettlement(scope with { Destination = "other" }))
            Assert.False(await outbox.ReleaseAsync(resend.OutboxRecordId, resend.DispatchAttempt, ct));
        Assert.False(await outbox.ReleaseAsync(second.OutboxRecordId, second.DispatchAttempt, ct));
        Assert.False(await guard.BeginSendAsync(second, destination, ct));
        Assert.Equal(publication.OutboxRecordId, resend.OutboxRecordId);
        Assert.Equal(publication.Payload, resend.Payload);
        Assert.Equal(1, resend.Generation);
        Assert.Equal(0, resend.FailureCount);
        Assert.False(await guard.BeginSendAsync(resend, "replacement", ct));
        var refused = Assert.Single((await admin.QueryAsync(new(Status: DeadLetterStatus.Open), ct)).Items);
        Assert.Equal(1, refused.Generation);
        Assert.Equal(0, refused.Failures);
        Assert.Equal("changed-destination", refused.Reason);
    }
}
