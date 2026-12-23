using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using static OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine;

namespace OrcaCore.Providers.SqlServer.Internal;

// All lookup coordinates are derived here for both physical writes and readback validation.
// A digest only locates a candidate. Compare the original key including trailing spaces.
internal sealed record WorkflowRecord(
    string Family, string Key, string Payload, Guid? Instance = null, Guid? Id = null,
    int? State = null, string? Lane = null, DateTimeOffset? Due = null, DateTimeOffset? Until = null,
    long? Turn = null, long? Generation = null, int? Attempt = null, Guid? TimerAttempt = null,
    Guid? Recipient = null, Guid? Subscription = null, Guid? Worker = null, string? Writer = null,
    string? Destination = null, string? Route = null, string? Start = null, long? Acceptance = null)
{
    internal static string Digest(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(key)));

    internal static string Json<T>(T value) => JsonSerializer.Serialize(value, SqlServerStateDocumentStore.JsonOptions);

    internal static T Parse<T>(string value) where T : class =>
        JsonSerializer.Deserialize<T>(value, SqlServerStateDocumentStore.JsonOptions)
        ?? throw new InvalidDataException($"An empty SQL Server {typeof(T).Name} record was found.");

    internal static string Target(string id, Guid instance) => Json(new[] { id, instance.ToString("D") });

    private static WorkflowRecord Delivery(InboxRecord row, bool copy)
    {
        var instance = row.InstanceId?.Value;
        var key = copy ? Target(row.EventId.Value, instance!.Value) : row.EventId.Value;
        return new(copy ? "target" : "inbox", key, Json(row), instance, State: (int)row.State, Lane: row.EventId.Value,
            Due: row.HandoffRetryNotBefore, Generation: row.Generation, Acceptance: row.AcceptanceSequence,
            Route: row.Route is null ? null : Digest(Json(row.Route)),
            Start: row.Envelope?.Route.StartIdempotencyKey is { } start ? Digest(start) : null);
    }

    internal static WorkflowRecord Work(StoredOutboxRecord row)
    {
        var write = row.Write;
        return new("outbox", write.OutboxRecordId.Value.ToString("D"), Json(row), row.InstanceId.Value,
            write.OutboxRecordId.Value, (int)row.State, write.Kind, write.RetryNotBefore,
            row.ClaimedUntil, row.WorkerTurn, write.Generation, write.DispatchAttempt,
            Recipient: write.RecipientHostId, Subscription: write.DagRunSubscriptionId,
            Worker: write.WorkerInstanceId, Writer: write.WorkerWriterKey, Destination: write.Destination);
    }

    internal static IEnumerable<WorkflowRecord> Encode(StateSnapshot state, OrderedKeys ordered)
    {
        foreach (var row in state.Inbox) yield return Delivery(row, false);
        foreach (var row in state.DefinitionFanoutTargets) yield return Delivery(row, true);
        foreach (var row in state.InboxRouteRevisions)
            yield return new("route", Json(row.Route), Json(row), row.Route.InstanceId?.Value);
        foreach (var row in state.StartIdempotency)
            yield return new("start", row.IdempotencyKey, Json(row), row.InstanceId.Value);
        foreach (var row in state.StartIntents)
            yield return new("intent", row.StartIdempotencyKey, Json(row), row.InstanceId?.Value, State: (int)row.State);
        foreach (var row in state.Outbox) yield return Work(row);
        for (var i = 0; i < state.Dispatched.Count; i++)
        {
            var row = state.Dispatched[i];
            yield return new("dispatch", ordered.Dispatch(i), Json(row), Id: row.OutboxRecordId.Value);
        }
        foreach (var row in state.Projections)
            yield return new("projection", ordered.For(row), Json(row), row.InstanceId.Value, row.History?.HistoryId);
        foreach (var row in state.History)
            yield return new("history", ordered.For(row), Json(row), Id: row.HistoryId);
        foreach (var row in state.Summaries)
            yield return new("summary", row.InstanceId.Value.ToString("D"), Json(row), row.InstanceId.Value,
                State: (int)row.Status, Lane: row.DefinitionId.Value.ToString());
        foreach (var row in state.Checkpoints)
            yield return new("checkpoint", row.InstanceId.Value.ToString("D"), Json(row), row.InstanceId.Value);
        foreach (var row in state.Timers)
            yield return new("timer", row.Request.TimerId.Value.ToString("D"), Json(row), row.Request.InstanceId.Value,
                row.Request.TimerId.Value, Due: row.Request.FireAt, Until: row.ClaimedUntil, TimerAttempt: row.Attempt);
        foreach (var row in state.Subscriptions)
            yield return new("subscription", row.Instance.Value.ToString("D"), Json(row), row.Instance.Value);
        foreach (var (key, row) in state.Recovery.Episodes)
        {
            if (key != row.Id) throw new InvalidDataException("An episode has a different storage identity.");
            yield return new("episode", key.ToString("D"), Json(row), row.Target ?? row.Producer,
                key, (int)row.Status, Generation: row.Generation, Acceptance: row.Order);
        }
        foreach (var (key, row) in state.Recovery.Receipts)
        {
            if (key != row.RequestId) throw new InvalidDataException("A receipt has a different storage identity.");
            yield return new("receipt", key.ToString("D"), Json(row), Id: key);
        }
        foreach (var row in state.Recovery.Audit)
            yield return new("audit", row.Id.ToString("D"), Json(row), Id: row.Id);
    }

    // Ordered bags may contain equal payloads. Store each occurrence under its own immutable key.
    internal sealed class OrderedKeys
    {
        private readonly Dictionary<object, string> keys = new(ReferenceEqualityComparer.Instance);
        private readonly List<string> dispatch = [];
        internal void Remember(object row, string key) => keys.Add(row, key);
        internal void RememberDispatch(string key) => dispatch.Add(key);
        internal string Dispatch(int index) => index < dispatch.Count ? dispatch[index] : Guid.CreateVersion7().ToString("D");
        internal string For(object row) => keys.TryGetValue(row, out var key) ? key : Guid.CreateVersion7().ToString("D");
    }

    internal static StateSnapshot Decode(IReadOnlyList<WorkflowRecord> rows, long highWater, OrderedKeys ordered,
        IReadOnlyList<WorkflowStreamState> streams)
    {
        var byFamily = rows.ToLookup(row => row.Family);
        T[] Read<T>(string family) where T : class => byFamily[family].Select(record =>
        {
            var row = Parse<T>(record.Payload);
            if (family is "projection" or "history") ordered.Remember(row, record.Key);
            if (family == "dispatch") ordered.RememberDispatch(record.Key);
            return row;
        }).ToArray();

        var state = new StateSnapshot(Read<InboxRecord>("inbox"), Read<InboxRecord>("target"),
            Read<RouteRevisionState>("route"), highWater, Read<StartedWorkflowIdempotencyRecord>("start"),
            Read<InboxStartIntentRecord>("intent"), Read<StoredOutboxRecord>("outbox"),
            Read<OutboxWrite>("dispatch"), Read<ProjectionWrite>("projection"),
            Read<ProjectionHistoryWrite>("history"), Read<WorkflowProjectionSnapshot>("summary"),
            Read<CheckpointWrite>("checkpoint"), streams, Read<StoredTimerSchedule>("timer"))
        {
            Subscriptions = Read<SubscriptionRegistration>("subscription"),
            Recovery = new()
            {
                Episodes = Read<FailureEpisode>("episode").ToDictionary(e => e.Id),
                Receipts = Read<RecoveryReceipt>("receipt").ToDictionary(r => r.RequestId),
                Audit = [.. Read<RecoveryAudit>("audit")]
            }
        };
        var derived = Encode(state, ordered).ToDictionary(row => (row.Family, row.Key));
        if (derived.Count != rows.Count || rows.Any(row =>
            !derived.TryGetValue((row.Family, row.Key), out var check) || check with { Payload = row.Payload } != row))
            throw new InvalidDataException("SQL Server workflow metadata disagrees with its original payload.");
        return state;
    }
}
