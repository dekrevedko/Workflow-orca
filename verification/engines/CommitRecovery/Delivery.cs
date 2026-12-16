using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;

namespace CommitRecovery;

internal sealed class Delivery(Guid identity)
{
    private readonly WorkflowStreamId stream = new(InstanceId.Parse(identity.ToString()));
    private readonly EventId input = EventId.Create($"input-{identity}");
    private readonly OutboxRecordId output = new(identity);
    private readonly string fingerprint = $"envelope-{identity}";
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;
    private readonly List<int> trace = [];

    private DurableEventEnvelope Envelope => new()
    {
        EventId = input, EventName = "paid", EventContractVersion = 1,
        CorrelationId = CorrelationId.Create("invoice"), OccurredAt = Epoch,
        Route = new DurableEventRouteEnvelope { Kind = "direct", InstanceId = stream.InstanceId }
    };

    private CheckpointWrite Checkpoint(int version) =>
        new(stream.InstanceId, new StreamVersion(version), "test", [(byte)version]);

    internal async Task PrepareAsync(IServiceProvider services, Evidence evidence, CancellationToken token)
    {
        var store = services.GetRequiredService<IWorkflowEventStore>();
        var result = await store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = stream, ExpectedVersion = StreamVersion.Empty, Checkpoint = Checkpoint(1),
            Events = [new WorkflowStartedEvent
            {
                InstanceId = stream.InstanceId, EventId = EventId.Create($"start-{identity}"),
                DefinitionId = DefinitionId.Parse(identity.ToString()), DefinitionVersion = DefinitionVersion.Initial,
                CommandId = new(identity), CausationId = new(identity), OccurredAt = Epoch
            }],
            InboxOperations = [new InboxWrite(input, InboxRecordState.Received)
                { EnvelopeFingerprint = fingerprint, Envelope = Envelope }]
        }, token);
        if (result.IsFailure) throw result.Error;
        await CheckAsync(services, evidence, token);
        await RejectAsync(store, Batch with { ExpectedVersion = StreamVersion.Empty }, token);
        trace.Add(3);
        await CheckAsync(services, evidence, token);
        // Isolate inbox CAS from the stream fence. The stream version is current.
        var stale = new InboxWrite(input, InboxRecordState.Applied) { ExpectedState = InboxRecordState.Applied };
        await RejectAsync(store, Batch with { InboxOperations = [stale] }, token);
        await CheckAsync(services, evidence, token);
        await RejectAsync(store, Batch with
        {
            InboxOperations = [stale with { EnvelopeFingerprint = fingerprint, Envelope = Envelope }]
        }, token);
        await CheckAsync(services, evidence, token);
        var missing = EventId.Create($"missing-{identity}");
        await RejectAsync(store, Batch with
        {
            InboxOperations = [new InboxWrite(missing, InboxRecordState.Applied)
            {
                ExpectedState = InboxRecordState.Received, EnvelopeFingerprint = "missing",
                Envelope = Envelope with { EventId = missing }
            }]
        }, token);
        if ((await services.GetRequiredService<IWorkflowInboxStore>().GetByEventIdAsync(missing, token)).HasValue)
            throw new InvalidDataException("Conditional transition inserted a missing record");
        await CheckAsync(services, evidence, token);
    }

    private ProviderCommitBatch Batch => new()
    {
        StreamId = stream, ExpectedVersion = new StreamVersion(1), Checkpoint = Checkpoint(2),
        InboxOperations = [new InboxWrite(input, InboxRecordState.Applied) { ExpectedState = InboxRecordState.Received }],
        OutboxRecords = [new OutboxWrite(output, OutboxKinds.WorkflowEvent, identity.ToByteArray())],
        Events = [new WorkflowStepCompletedEvent
        {
            InstanceId = stream.InstanceId, EventId = EventId.Create($"apply-{identity}"),
            CommandId = new(identity), CausationId = new(identity), OccurredAt = Epoch, StepPath = "invoice"
        }]
    };

    private static async Task RejectAsync(IWorkflowEventStore store, ProviderCommitBatch batch, CancellationToken token)
    {
        var result = await store.AppendAsync(batch, token);
        if (!result.IsFailure || result.Error is not WorkflowConcurrencyException)
            throw new InvalidDataException("Expected inbox or stream conflict");
    }

    internal async Task CommitAsync(IServiceProvider services, CancellationToken token)
    {
        var result = await services.GetRequiredService<IWorkflowEventStore>().AppendAsync(Batch, token);
        if (result.IsFailure) throw result.Error;
        if (result.Value.NewVersion.Value != 2) throw new InvalidDataException("Unexpected stream head");
    }

    internal async Task CheckAsync(IServiceProvider services, Evidence evidence, CancellationToken token)
    {
        var store = services.GetRequiredService<IWorkflowEventStore>();
        var events = await store.LoadTailAsync(stream, StreamVersion.Empty, token);
        var checkpoint = (await store.LoadCheckpointAsync(stream.InstanceId, token)).Value;
        var row = (await services.GetRequiredService<IWorkflowInboxStore>().GetByEventIdAsync(input, token)).Value;
        var effect = await services.GetRequiredService<IWorkflowOutboxStore>().GetDispatchSnapshotAsync(output, token);
        int[] observed = [events.Count, checked((int)checkpoint.StreamVersion.Value),
            row.State switch { InboxRecordState.Received => 0, InboxRecordState.Applied => 1, _ => -1 },
            !effect.HasValue ? 0 : effect.Value.State == OutboxRecordState.Pending ? 1 : -1];
        var expected = await evidence.PredictAsync([25, .. trace]);
        if (!expected.SequenceEqual(observed) || !stream.InstanceId.Equals(row.InstanceId) ||
            row.EnvelopeFingerprint != fingerprint || !input.Equals(row.Envelope?.EventId) ||
            !checkpoint.Payload.SequenceEqual(Checkpoint(events.Count).Payload) ||
            events[0] is not WorkflowStartedEvent || (events.Count == 2 && events[1] != Batch.Events[0]))
            throw new InvalidDataException($"Delivery {string.Join(',', trace)} expected {string.Join(',', expected)} got {string.Join(',', observed)}");
    }

    internal async Task RecoverAsync(IServiceProvider services, Evidence evidence, bool committed, CancellationToken token)
    {
        // The test controller knows the injected fault. The retry itself always resubmits the same batch.
        trace.Add(committed ? 1 : 0);
        await CheckAsync(services, evidence, token);
        var store = services.GetRequiredService<IWorkflowEventStore>();
        var retried = await store.AppendAsync(Batch, token);
        if (retried.IsFailure ? !committed || retried.Error is not WorkflowConcurrencyException
                              : committed || retried.Value.NewVersion.Value != 2)
            throw new InvalidDataException("Ambiguous retry disagreed with the recovered prefix");
        trace.Add(2);
        await CheckAsync(services, evidence, token);
        await RejectAsync(store, Batch, token);
        trace.Add(2);
        var inbox = services.GetRequiredService<IWorkflowInboxStore>();
        var replay = await inbox.AcceptAsync(new(Envelope, fingerprint, Epoch), token);
        var collision = await inbox.AcceptAsync(new(Envelope, fingerprint + "-changed", Epoch), token);
        if (replay.Disposition != InboxAcceptanceCommitDisposition.Duplicate ||
            collision.Disposition != InboxAcceptanceCommitDisposition.Conflict)
            throw new InvalidDataException($"Inbox replay {replay.Disposition} / {collision.Disposition}");
        await CheckAsync(services, evidence, token);
        var outbox = services.GetRequiredService<IWorkflowOutboxStore>();
        var rows = await outbox.ClaimAsync(new OutboxClaimRequest(2, Epoch.AddDays(1), TimeSpan.FromMinutes(1))
            { KindSelector = OutboxKindSelector.Including(OutboxKinds.WorkflowEvent) }, token);
        var row = rows.Single();
        if (row.OutboxRecordId != output || !row.Payload.SequenceEqual(identity.ToByteArray()) ||
            !await outbox.MarkAsync(output, row.DispatchAttempt, OutboxRecordState.Dispatched, token))
            throw new InvalidDataException("Missing or incorrect outbox payload");
        if ((await outbox.GetDispatchSnapshotAsync(output, token)).Value.State != OutboxRecordState.Dispatched)
            throw new InvalidDataException("Disposition did not persist");
        Console.WriteLine($"Atomic delivery recovered {(committed ? "simulated lost reply" : "rollback")} with one outbox record");
    }
}
