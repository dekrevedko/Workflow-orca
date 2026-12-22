using System.Text.Json;
using OrcaCore.Abstractions.Providers;
using static OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine;
using static OrcaCore.Providers.SqlServer.Internal.WorkflowRecord;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

// This reader admits only the complete workflow document emitted by the pinned source.
// In particular, runtime defaults must never manufacture missing recovery evidence.
internal static partial class LegacyWorkflow
{
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    internal static StateSnapshot Decode(string rawWorkflow, long workerHighWater)
    {
        try
        {
            using var raw = JsonDocument.Parse(rawWorkflow, Strict);
            var root = raw.RootElement;
            Require(root.ValueKind == JsonValueKind.Object, "workflow");
            foreach (var name in new[] { "inbox", "definitionFanoutTargets", "inboxRouteRevisions", "startIdempotency",
                         "startIntents", "outbox", "dispatched", "projections", "history", "summaries", "checkpoints",
                         "streams", "timers", "subscriptions" })
                Require(root.GetProperty(name).ValueKind == JsonValueKind.Array, name);
            var ledger = root.GetProperty("recovery");
            Require(ledger.GetProperty("episodes").ValueKind == JsonValueKind.Object &&
                ledger.GetProperty("receipts").ValueKind == JsonValueKind.Object &&
                ledger.GetProperty("audit").ValueKind == JsonValueKind.Array, "recovery");
            Require(root.GetProperty("nextInboxAcceptanceSequence").TryGetInt64(out var sequence) &&
                sequence is >= 0 and < long.MaxValue, "acceptance ceiling");
            ValidateRawIdentities(root, ledger);
            var state = SqlServerWorkflowStore.ReadSnapshot(rawWorkflow);
            // Compare the complete JSON shape including explicit nulls. No live engine is
            // constructed, no workflow callback is invoked, and no event is re-encoded for import.
            using var typed = JsonDocument.Parse(Json(state), Strict);
            Require(JsonElement.DeepEquals(root, typed.RootElement), "unknown, lost or synthesized fields");
            ValidateKeys(state, workerHighWater);
            ValidateDeliveries(state);
            VerifyLineage(state);
            return state;
        }
        catch (Exception error) when (error is JsonException or ArgumentException or FormatException or
            InvalidOperationException or KeyNotFoundException or OverflowException or NotSupportedException or NullReferenceException)
        {
            throw new InvalidDataException("Unsupported or damaged workflow snapshot.", error);
        }
    }

    private static void Require(bool valid, string label)
    {
        if (!valid) throw new InvalidDataException($"Workflow conversion rejected inconsistent {label}.");
    }

    private static void Distinct<T>(IEnumerable<T> values, string family)
    {
        var unique = new HashSet<T>();
        foreach (var value in values)
            Require(value is not null && unique.Add(value), family);
    }

    private static void ValidateRawIdentities(JsonElement root, JsonElement ledger)
    {
        foreach (var name in new[] { "streams", "summaries", "checkpoints" })
            Distinct(root.GetProperty(name).EnumerateArray().Select(item => item.GetProperty("instanceId").GetGuid()), name);
        Distinct(root.GetProperty("subscriptions").EnumerateArray().Select(item => item.GetProperty("instance").GetGuid()),
            "subscription owner");
        Distinct(root.GetProperty("inbox").EnumerateArray().Select(item => item.GetProperty("eventId").GetString()), "inbox");
        Distinct(root.GetProperty("definitionFanoutTargets").EnumerateArray().Select(item =>
            (item.GetProperty("eventId").GetString(), item.GetProperty("instanceId").GetGuid())), "target");
        Distinct(root.GetProperty("startIdempotency").EnumerateArray().Select(item =>
            item.GetProperty("idempotencyKey").GetString()), "start");
        Distinct(root.GetProperty("startIntents").EnumerateArray().Select(item =>
            item.GetProperty("startIdempotencyKey").GetString()), "intent");
        Distinct(root.GetProperty("outbox").EnumerateArray().Select(item =>
            item.GetProperty("write").GetProperty("outboxRecordId").GetGuid()), "outbox");
        Distinct(root.GetProperty("timers").EnumerateArray().Select(item =>
            item.GetProperty("request").GetProperty("timerId").GetGuid()), "timer");
        Distinct(root.GetProperty("inboxRouteRevisions").EnumerateArray().Select(item =>
            item.GetProperty("route").GetRawText()), "route");
        foreach (var collection in new[] { "episodes", "receipts" })
        {
            var identities = new HashSet<Guid>();
            var property = collection == "episodes" ? "id" : "requestId";
            foreach (var entry in ledger.GetProperty(collection).EnumerateObject())
                Require(Guid.TryParseExact(entry.Name, "D", out var key) && identities.Add(key) &&
                    entry.Value.GetProperty(property).GetGuid() == key, "recovery dictionary key");
        }
        Distinct(ledger.GetProperty("audit").EnumerateArray().Select(a => a.GetProperty("id").GetGuid()), "audit");
    }

    private static void ValidateKeys(StateSnapshot state, long ceiling)
    {
        Require(ceiling is >= 0 and < long.MaxValue, "worker ceiling");
        Distinct(state.Streams.Select(x => x.InstanceId), "stream");
        Distinct(state.Summaries.Select(x => x.InstanceId), "summary");
        Distinct(state.Checkpoints.Select(x => x.InstanceId), "checkpoint");
        Distinct(state.StartIdempotency.Select(x => x.IdempotencyKey), "start key");
        Distinct(state.StartIntents.Select(x => x.StartIdempotencyKey), "start intent");
        Distinct(state.InboxRouteRevisions.Select(x => x.Route), "route");
        Distinct(state.Timers.Select(x => x.Request.TimerId), "timer");
        Distinct(state.Outbox.Select(x => x.Write.OutboxRecordId), "work");
        Distinct(state.Subscriptions.Select(x => x.Instance), "subscription");
        Distinct(state.Recovery.Audit.Select(x => x.Id), "audit");
        Distinct(state.Recovery.Episodes.Values.Select(e => (e.DeliveryId, e.Generation)), "episode generation");
        foreach (var (key, item) in state.Recovery.Episodes)
            Require(key == item.Id && key != Guid.Empty && item.Revision > 0 && item.Generation >= 0 &&
                Enum.IsDefined(item.Status) && Enum.IsDefined(item.Direction), "episode");
        foreach (var (key, receipt) in state.Recovery.Receipts)
            Require(key == receipt.RequestId && key != Guid.Empty && state.Recovery.Audit.Any(a => a.RequestId == key),
                "receipt identity or audit");
        foreach (var registration in state.Subscriptions)
        {
            Require(registration.Interests.Length > 0, "empty subscription");
            Distinct(registration.Interests.SelectMany(i => i.Members.Select(m => (m.EventName, m.Version, i.Correlation))),
                "subscription member");
        }
        foreach (var timer in state.Timers)
            Require(timer.Request.InstanceId is not null && timer.Attempt.HasValue == timer.ClaimedUntil.HasValue &&
                timer.Attempt != Guid.Empty, "timer claim");
        foreach (var row in state.Outbox)
            Require(row.InstanceId is not null && row.WorkerTurn >= 0 && row.WorkerTurn <= ceiling &&
                Enum.IsDefined(row.State) && row.Write.DispatchAttempt >= 0 && row.Write.Generation >= 0 &&
                row.Write.Payload is not null && !string.IsNullOrEmpty(row.Write.Kind) &&
                (row.State == OutboxRecordState.Claimed ? row.Write.DispatchAttempt > 0 : row.ClaimedUntil is null),
                "work identity, turn or lease");
        foreach (var start in state.StartIntents)
            Require(Enum.IsDefined(start.State) && start.WorkflowInputPayload is not null, "start intent");
        Require(state.InboxRouteRevisions.All(r => r.Revision >= 0), "route revision");
    }

    private static void ValidateDeliveries(StateSnapshot state)
    {
        var roots = state.Inbox.ToDictionary(r => r.EventId);
        Distinct(state.DefinitionFanoutTargets.Select(r => (r.EventId, r.InstanceId)), "fanout copy");
        var orders = new HashSet<long>();
        foreach (var row in state.Inbox.Concat(state.DefinitionFanoutTargets))
        {
            var envelopeOnly = row.Route is null && row.InstanceId is null &&
                row.Envelope?.Route.Kind is InboxRouteKinds.Subscriptions or InboxRouteKinds.DefinitionFanout;
            Require(Enum.IsDefined(row.State) && row.Generation >= 0 &&
                (row.Envelope is null || row.Envelope.EventId.Equals(row.EventId)) &&
                (row.Envelope?.Route.Kind != InboxRouteKinds.Direct ||
                    row.InstanceId is not null && row.InstanceId.Equals(row.Envelope.Route.InstanceId)) &&
                (row.AcceptanceSequence == 0 ? envelopeOnly : row.AcceptanceSequence > 0 &&
                 row.AcceptanceSequence <= state.NextInboxAcceptanceSequence && orders.Add(row.AcceptanceSequence)),
                "delivery order or envelope");
        }
        foreach (var copy in state.DefinitionFanoutTargets)
            Require(copy.InstanceId is not null && roots.TryGetValue(copy.EventId, out var root) &&
                root.EnvelopeFingerprint == copy.EnvelopeFingerprint && Json(root.Envelope) == Json(copy.Envelope),
                "fanout root");
    }

    internal static async Task<byte[]> ReconcileAsync(StateSnapshot expected, OfflineStore target, CancellationToken token)
    {
        await CompareStorageAsync(expected, target, token).ConfigureAwait(false);
        var restored = await SqlServerWorkflowRecords.ReadAllAsync(target.Connection, target.Transaction, target.Prefix, token)
            .ConfigureAwait(false);
        VerifyLineage(restored);
        return await WitnessAsync(target, token).ConfigureAwait(false);
    }
}
