using System.Security.Cryptography;
using System.Text;
using static OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine;
using static OrcaCore.Providers.SqlServer.Internal.WorkflowRecord;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal static partial class LegacyWorkflow
{
    // This comparison deliberately does not call the writer's Encode/Decode. Enumerate
    // every source family and compare every physical occurrence, including repeated bags.
    private static async Task CompareStorageAsync(StateSnapshot expected, OfflineStore target, CancellationToken token)
    {
        var families = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
        void Expect<T>(string family, IEnumerable<T> values) =>
            families.Add(family, new Queue<string>(values.Select(value => Json(value))));
        Expect("inbox", expected.Inbox);
        Expect("target", expected.DefinitionFanoutTargets);
        Expect("route", expected.InboxRouteRevisions);
        Expect("start", expected.StartIdempotency);
        Expect("intent", expected.StartIntents);
        Expect("outbox", expected.Outbox);
        Expect("dispatch", expected.Dispatched);
        Expect("projection", expected.Projections);
        Expect("history", expected.History);
        Expect("summary", expected.Summaries);
        Expect("checkpoint", expected.Checkpoints);
        Expect("timer", expected.Timers);
        Expect("subscription", expected.Subscriptions);
        Expect("episode", expected.Recovery.Episodes.Values);
        Expect("receipt", expected.Recovery.Receipts.Values);
        Expect("audit", expected.Recovery.Audit);

        var streams = expected.Streams.ToDictionary(s => s.InstanceId.Value);
        var positions = new Dictionary<Guid, int>();
        var members = new Dictionary<(Guid, int), (string Name, int Version, string? Correlation)>();
        foreach (var row in expected.Subscriptions)
        {
            var ordinal = 0;
            foreach (var interest in row.Interests)
                foreach (var member in interest.Members)
                    members.Add((row.Instance.Value, ordinal++), (member.EventName, member.Version, interest.Correlation));
        }
        await using var command = target.Command($"""
            select high_water from {target.Prefix}orcacore_acceptance where singleton=1;
            select instance_id,stream_version from {target.Prefix}orcacore_stream_heads;
            select instance_id,stream_version,event_type,payload from {target.Prefix}orcacore_stream_events
                order by instance_id,stream_version;
            select family,payload_json,revision,key_text,key_digest from {target.Prefix}orcacore_workflow_records order by ordinal;
            select instance_id,ordinal,event_name,version,correlation,lookup_digest from {target.Prefix}orcacore_subscription_members;
            """);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        Require(await reader.ReadAsync(token).ConfigureAwait(false) &&
            reader.GetInt64(0) == expected.NextInboxAcceptanceSequence &&
            !await reader.ReadAsync(token).ConfigureAwait(false), "acceptance high water");
        Require(await reader.NextResultAsync(token).ConfigureAwait(false), "heads");
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            Require(streams.TryGetValue(id, out var stream) && reader.GetInt64(1) == stream.Events.Count &&
                positions.TryAdd(id, 0), "durable head");
        }
        Require(streams.Count == positions.Count && await reader.NextResultAsync(token).ConfigureAwait(false), "stream inventory");
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            Require(positions.TryGetValue(id, out var at) && reader.GetInt64(1) == at + 1L &&
                at < streams[id].Events.Count, "stream order");
            var fact = streams[id].Events[at];
            Require(reader.GetString(2) == fact.EventType && reader.GetString(3) == fact.Payload, "fact bytes");
            positions[id] = at + 1;
        }
        Require(positions.All(p => streams[p.Key].Events.Count == p.Value), "stream suffix");
        Require(await reader.NextResultAsync(token).ConfigureAwait(false), "records");
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var family = reader.GetString(0);
            Require(families.TryGetValue(family, out var queue) && queue.TryDequeue(out var item) &&
                item == reader.GetString(1) && reader.GetInt64(2) == 0, family + " order, bytes or revision");
            Require(SHA256.HashData(Encoding.Unicode.GetBytes(reader.GetString(3)))
                .AsSpan().SequenceEqual(reader.GetFieldValue<byte[]>(4)), "key digest");
        }
        Require(families.Values.All(q => q.Count == 0), "missing records");
        Require(await reader.NextResultAsync(token).ConfigureAwait(false), "member inventory");
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var key = (reader.GetGuid(0), reader.GetInt32(1));
            Require(members.Remove(key, out var member) && reader.GetString(2) == member.Name &&
                reader.GetInt32(3) == member.Version &&
                (reader.IsDBNull(4) ? null : reader.GetString(4)) == member.Correlation, "subscription member");
            var json = Json(new { name = member.Name, version = member.Version, correlation = member.Correlation });
            Require(SHA256.HashData(Encoding.Unicode.GetBytes(json)).AsSpan().SequenceEqual(reader.GetFieldValue<byte[]>(5)),
                "subscription lookup digest");
        }
        Require(members.Count == 0, "lost subscription member");
    }

    private static async Task<byte[]> WitnessAsync(OfflineStore target, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (table, key) in new[]
        {
            ("orcacore_acceptance", "singleton"), ("orcacore_stream_heads", "instance_id"),
            ("orcacore_stream_events", "instance_id,stream_version"), ("orcacore_workflow_records", "ordinal"),
            ("orcacore_subscription_members", "instance_id,ordinal")
        })
        {
            hash.AppendData(Encoding.UTF8.GetBytes(table));
            hash.AppendData(await target.HashAsync(table, key, token).ConfigureAwait(false));
        }
        return hash.GetHashAndReset();
    }
}
