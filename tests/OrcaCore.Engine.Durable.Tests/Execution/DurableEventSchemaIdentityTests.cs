using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Execution;

public sealed class DurableEventSchemaIdentityTests
{
    private readonly DefinitionId id = DefinitionId.New();
    private readonly StartIdempotencyKey key = StartIdempotencyKey.Create("same-wire-bytes");
    private readonly EventId eventId = EventId.Create("payment");
    private readonly EventName name = EventName.Create("invoice.paid");

    private WorkflowInboundEvent<TPayload> Event<TInput, TPayload>(TInput input, TPayload payload, EventId? other = null) =>
        WorkflowInboundEvent<TPayload>.Create(
            WorkflowEventContract<TPayload>.Create(name, EventContractVersion.Initial),
            other ?? eventId,
            CorrelationId.Create("payment"),
            null,
            DateTimeOffset.UnixEpoch,
            new WorkflowEventRoute.StartOrDeliver<TInput>(id, DefinitionVersion.Initial, key, input),
            payload);

    [Fact]
    public void WireSchemaIsIndependentOfContentAndClrName()
    {
        var original = DurableInboundEventNormalizer.Normalize(Event(42, 42));
        var otherPayload = DurableInboundEventNormalizer.Normalize(Event(42, 42L));
        var otherInput = DurableInboundEventNormalizer.Normalize(Event(42L, 42));

        Assert.Equal(original.Envelope.Payload, otherPayload.Envelope.Payload);
        Assert.Equal(original.Envelope.Route.WorkflowInputPayload, otherInput.Envelope.Route.WorkflowInputPayload);
        Assert.NotNull(original.Envelope.PayloadSchemaDigest);
        Assert.NotNull(original.Envelope.Route.WorkflowInputSchemaDigest);
        Assert.NotEqual(original.Envelope.PayloadSchemaDigest, otherPayload.Envelope.PayloadSchemaDigest);
        Assert.NotEqual(original.Envelope.Route.WorkflowInputSchemaDigest, otherInput.Envelope.Route.WorkflowInputSchemaDigest);
        Assert.NotEqual(original.Fingerprint, otherPayload.Fingerprint);
        Assert.NotEqual(original.Fingerprint, otherInput.Fingerprint);
        var first = DurableInboundEventNormalizer.Normalize(Event(new Before(42), new Before(42)));
        var renamed = DurableInboundEventNormalizer.Normalize(Event(new After(42), new After(42)));
        Assert.Equal(first.Fingerprint, renamed.Fingerprint);
    }

    [Fact]
    public async Task AcceptedEventIsComparedBeforeReaderAndStartChecks()
    {
        using var store = new InMemoryWorkflowProvider();
        var token = TestContext.Current.CancellationToken;
        var canonical = Event(42, 42);
        await ReserveAsync(store, canonical, token);
        var ingress = new DurableWorkflowEventIngressCore(Runtime(store), store, store, driveAfterAcceptance: false);
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(canonical, token));
        Assert.IsType<WorkflowEventAcceptanceRejection.EventConflict>(
            Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(
                await ingress.AcceptAsync(Event(42L, 42), token)).Reason);
        Assert.IsType<WorkflowEventAcceptanceRejection.EventConflict>(
            Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(
                await ingress.AcceptAsync(Event(42, 42L), token)).Reason);
    }

    [Fact]
    public async Task IncompatiblePendingBytesCannotReachInitOrCreateAStart()
    {
        using var store = new InMemoryWorkflowProvider();
        var token = TestContext.Current.CancellationToken;
        var accepted = await ReserveAsync(store, Event(42L, 5), token);
        var intent = await store.GetStartIntentAsync(key.Value, token);
        Assert.Equal(accepted.Envelope.Route.WorkflowInputSchemaDigest, intent.Value.WorkflowInputSchemaDigest);
        var calls = 0;
        var workflow = Workflow.Durable<int>(id, DefinitionVersion.Initial)
            .Init<int>(input => { calls++; return input; }).End().Build();
        var runtime = Runtime(store);
        runtime.RegisterDefinition(workflow);
        var attempt = await runtime.TryMaterializePendingStartAsync(accepted.Envelope, token);
        Assert.Equal(PendingStartMaterializationDisposition.Unresolvable, attempt.Disposition);
        Assert.Equal(0, calls);
        Assert.False((await store.GetStartedAsync(key.Value, token)).HasValue);

        var result = await new DurableStartService(new DurableCommandProcessor(store))
            .StartOrGetAsync(Request(42), token);
        Assert.NotNull(result.ConflictingPendingIntent);
        Assert.False((await store.GetStartedAsync(key.Value, token)).HasValue);
    }

    [Fact]
    public async Task IncompatibleDirectStartDoesNotOccupyTheKey()
    {
        using var store = new InMemoryWorkflowProvider();
        var token = TestContext.Current.CancellationToken;
        var runtime = Runtime(store);
        runtime.RegisterDefinition(Workflow.Durable<int>(id, DefinitionVersion.Initial)
            .Init<int>(input => input).End().Build());
        await Assert.ThrowsAsync<WorkflowVersionException>(() =>
            runtime.StartOrGetAsync<long, int>(key.Value, id, DefinitionVersion.Initial, 42L, token));
        Assert.False((await store.GetStartedAsync(key.Value, token)).HasValue);
        var valid = await runtime.StartOrGetAsync<int, int>(key.Value, id, DefinitionVersion.Initial, 42, token);
        Assert.True(valid.Created);
    }

    [Fact]
    public async Task StartedKeyComparesSchemaAcrossServiceReplacement()
    {
        using var store = new InMemoryWorkflowProvider();
        var token = TestContext.Current.CancellationToken;
        var service = new DurableStartService(new DurableCommandProcessor(store));
        var original = Request(42);
        var changed = Request(42L);
        Assert.Equal(original.InputFingerprint, changed.InputFingerprint);
        var started = await service.StartOrGetAsync(original, token);
        Assert.True(started.Created);
        foreach (var candidate in new[] { service, new DurableStartService(new DurableCommandProcessor(store)) })
        {
            var incompatible = await candidate.StartOrGetAsync(changed, token);
            Assert.NotNull(incompatible.ConflictingBinding);
            Assert.Equal(original.Input!.SchemaDigest, incompatible.ConflictingBinding.InputSchemaDigest);
            var duplicate = await candidate.StartOrGetAsync(original, token);
            Assert.Equal(started.InstanceId, duplicate.InstanceId);
            Assert.False(duplicate.Created);
            Assert.Null(duplicate.ConflictingBinding);
        }
    }

    private StartOrGetRequest Request<T>(T input)
    {
        var captured = DurableStartInput.Capture(input);
        return new StartOrGetRequest(key.Value, id, DefinitionVersion.Initial, "plan",
            captured.Fingerprint.Value, captured.Payload, DateTimeOffset.UnixEpoch);
    }

    private static DurableWorkflowRuntime Runtime(InMemoryWorkflowProvider store) =>
        new(new DurableCommandProcessor(store), new DurableDefinitionRegistry(), TimeProvider.System, projectionStore: store);

    private async Task<NormalizedDurableInboundEvent> ReserveAsync(
        InMemoryWorkflowProvider store, WorkflowInboundEvent inbound, CancellationToken token)
    {
        var normalized = DurableInboundEventNormalizer.Normalize(inbound);
        var route = normalized.Envelope.Route;
        var result = await store.AcceptStartOrDeliverAsync(
            new InboxStartOrDeliverAcceptance(
                new InboxAcceptance(normalized.Envelope, normalized.Fingerprint, DateTimeOffset.UnixEpoch),
                id, DefinitionVersion.Initial, key.Value, route.WorkflowInputContentType!,
                route.WorkflowInputPayload!, DurableWorkflowInputFingerprint.Create(route.WorkflowInputPayload)), token);
        Assert.Equal(InboxAcceptanceCommitDisposition.Accepted, result.Disposition);
        return normalized;
    }

    private sealed record Before(int Value);
    private sealed record After(int Value);
}
