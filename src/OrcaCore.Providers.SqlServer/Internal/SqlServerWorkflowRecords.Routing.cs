using System.Data;
using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using static OrcaCore.Providers.SqlServer.Internal.WorkflowRecord;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerWorkflowRecords
{
    internal sealed class RoutingChangedException : Exception;
    internal sealed class OrdinaryBusyException : Exception;

    // The phases below also order the separate admission queries. A writer may
    // discover later keys under earlier locks, never the reverse.
    private static IEnumerable<(string Purpose, string Key, bool Shared)> Ordered(
        IEnumerable<(string Purpose, string Key)> keys, bool shared = false) =>
        keys.Distinct().OrderBy(k => k.Purpose, StringComparer.Ordinal).ThenBy(k => k.Key, StringComparer.Ordinal)
            .Select(k => (k.Purpose, k.Key, shared));

    private Task ReserveAsync(IEnumerable<(string Purpose, string Key)> keys, CancellationToken token,
        bool shared = false) =>
        SqlServerTransactionLocks.ReserveManyAsync(connection, transaction, prefix + "orcacore_execution_store",
            Ordered(keys, shared), token);

    private IEnumerable<WorkflowRecord> Family(string family) =>
        original.Values.Select(v => v.Record).Where(r => r.Family == family);

    private static (string, string) Recipient(Guid id) => ("recipient", id.ToString("D"));
    private static (string, string) Start(string key) => ("start", Digest(key));
    private static (string, string) Route(string key) => ("route", Digest(key));

    private bool CreatesDelivery(ProviderCommitBatch batch) =>
        batch.InboxOperations.Any(op => !op.ExpectedState.HasValue && !string.IsNullOrWhiteSpace(op.EnvelopeFingerprint)
            && !original.ContainsKey(("inbox", op.EventId.Value)));

    private IEnumerable<(string, string)> Membership(ProviderCommitBatch batch)
    {
        if (batch.ProjectionOperations.Count != 0)
        {
            foreach (var summary in Family("summary")) yield return ("definition", summary.Lane!);
            foreach (var projection in batch.ProjectionOperations)
                if (projection.InstanceSnapshot is { } snapshot)
                    yield return ("definition", snapshot.DefinitionId.Value.ToString("D"));
        }
        if (batch.InboxTargetPoisonOperations.Count == 0 && batch.Subscriptions is not { Length: > 0 }) yield break;
        var prior = Family("subscription").Select(row => Parse<SubscriptionRegistration>(row.Payload)).SingleOrDefault();
        if (prior is not null) yield return ("definition", prior.Definition.Value.ToString("D"));
        if (batch.Checkpoint?.DefinitionId is { } definition) yield return ("definition", definition.Value.ToString("D"));
        foreach (var interest in (prior?.Interests ?? []).Concat(batch.Subscriptions ?? []))
        foreach (var member in interest.Members)
            yield return ("member", MemberDigest(member.EventName, member.Version, interest.Correlation));
    }

    private IEnumerable<string> AppendRoutes(ProviderCommitBatch batch)
    {
        foreach (var mutation in batch.InboxRouteMutations) yield return Json(mutation.Route);
        foreach (var item in original.Values.Where(v => v.Record.Family is "inbox" or "target"))
        {
            var delivery = Parse<InboxRecord>(item.Record.Payload);
            if (delivery.Route is not null) yield return Json(delivery.Route);
            if (delivery is not { State: InboxRecordState.Received, Envelope: { } input }) continue;
            if (delivery.InstanceId is null && input.Route.StartIdempotencyKey is { } start &&
                batch.StartIdempotencyOperations.Any(op => op.IdempotencyKey == start))
                yield return Json(InboxRouteKey.Direct(batch.StreamId.InstanceId, EventName.Create(input.EventName),
                    new EventContractVersion(input.EventContractVersion), input.CorrelationId));
            if (delivery.Route?.Kind == InboxRouteKinds.DefinitionFanoutTarget &&
                batch.Subscriptions?.SingleOrDefault(i => i.Matches(input)) is { } interest)
                yield return Json(InboxRouteKey.SubscriptionTarget(batch.StreamId.InstanceId, batch.Checkpoint!.DefinitionId!, interest.Name));
        }
    }

    private async Task<Guid[]?> ReserveAppendAsync(ProviderCommitBatch batch, CancellationToken token)
    {
        // Discovery is provisional. A new records object rechecks the same inputs
        // after reservation and authority acquisition, before applying the batch.
        try { await DiscoverAppendAsync(batch, token).ConfigureAwait(false); }
        catch (DBConcurrencyException) { throw new RoutingChangedException(); }

        var id = batch.StreamId.InstanceId.Value;
        var deliveries = AppendKeys(batch).Concat(original.Keys)
            .Where(k => k.Family is "inbox" or "target" or "episode").Select(k => (k.Family, Digest(k.Key)));
        var work = AppendKeys(batch).Where(k => k.Family is "outbox" or "timer").Select(k => (k.Family, Digest(k.Key)));
        // Changes to different members of one definition can run concurrently.
        // Fanout takes the corresponding exclusive predicate, including when empty.
        List<(string Purpose, string Key, bool Shared)> reservations =
        [
            .. Ordered(Membership(batch), shared: true),
            .. Ordered(batch.StartIdempotencyOperations.Select(s => Start(s.IdempotencyKey))),
            ("recipient", id.ToString("D"), false),
            .. Ordered(deliveries),
            .. Ordered(AppendRoutes(batch).Select(Route))
        ];
        if (CreatesDelivery(batch)) reservations.Add(("accept", "sequence", false));
        Guid[]? witnesses = null;
        if (batch.Ordinary is { Policy.Local: false } ordinary)
        {
            // A queued admission can outlive several complete changes of the
            // active set. Reserve the budget in its normal position first, so
            // the witness list cannot go stale while waiting for the same key.
            reservations.Add(("ordinary", Convert.ToHexString(ordinary.Key), false));
            try
            {
                await SqlServerTransactionLocks.ReserveManyAsync(connection, transaction, prefix + "orcacore_execution_store",
                    reservations, token).ConfigureAwait(false);
            }
            catch (SqlException error) when (error.Number == 51001 && !token.IsCancellationRequested)
            {
                // Only the pre-write ordinary application lock timed out. No
                // mutation or ambiguous commit may use this retry path.
                throw new OrdinaryBusyException();
            }
            reservations.Clear();
            witnesses = await RelationalInstanceAuthority.DiscoverOrdinaryAsync(connection, transaction,
                prefix, ordinary, token).ConfigureAwait(false);
            foreach (var owner in witnesses)
                reservations.Add(("aggregate", owner.ToString("D"), false));
        }
        else reservations.Add(("aggregate", id.ToString("D"), false));
        reservations.AddRange(Ordered(work));
        await SqlServerTransactionLocks.ReserveManyAsync(connection, transaction, prefix + "orcacore_execution_store",
            reservations, token).ConfigureAwait(false);
        return witnesses;
    }

    private async Task DiscoverAppendAsync(ProviderCommitBatch batch, CancellationToken token)
    {
        // One indexed query for all candidate records. Finalized delivery history
        // cannot lose a wait, be retired or be rebound to a new subscription.
        var terminal = batch.InboxTargetPoisonOperations.Count != 0;
        var registration = batch.Subscriptions is { Length: > 0 };
        var queries = new List<string>();
        var parameters = new List<SqlParameter> { new("@id", batch.StreamId.InstanceId.Value) };
        if (terminal || registration || batch.ProjectionOperations.Count != 0)
        {
            queries.Add($"""
                union all select {Columns} from {prefix}orcacore_workflow_records r
                    with (forceseek(ix_orcacore_records_instance(family,instance_id,state)))
                where r.instance_id=@id and r.family in ('inbox','target') and r.state=@received
                    and (@terminal=1 or (@registration=1 and r.family='target') or r.generation>0)
                """);
            parameters.Add(new("@received", SqlDbType.Int) { Value = (int)InboxRecordState.Received });
            parameters.Add(new("@terminal", terminal));
            parameters.Add(new("@registration", registration));
        }
        if (terminal || batch.ProjectionOperations.Count != 0)
            queries.Add($"""
                union all select {Columns} from {prefix}orcacore_workflow_records r
                    with (forceseek(ix_orcacore_records_instance(family,instance_id)))
                where r.instance_id=@id and r.family='episode'
                """);
        if (batch.StartIdempotencyOperations.Count != 0)
        {
            queries.Add($"""
                union all select {Columns} from openjson(@starts) s
                join {prefix}orcacore_workflow_records r with (forceseek(ix_orcacore_records_start(family,start_digest)))
                    on r.family='inbox' and r.start_digest=convert(binary(32),s.value,2)
                where r.start_digest is not null and r.instance_id is null
                """);
            parameters.Add(TextParameter("@starts", Json(batch.StartIdempotencyOperations.Select(s => Digest(s.IdempotencyKey)).Distinct())));
        }
        if (batch.InboxRouteMutations.Count != 0)
        {
            queries.Add($"""
                union all select {Columns} from openjson(@routes) s
                join {prefix}orcacore_workflow_records r with (forceseek(ix_orcacore_records_route(family,route_digest,state)))
                    on r.family='inbox' and r.route_digest=convert(binary(32),s.value,2) and r.state=@poisoned
                where r.route_digest is not null and r.instance_id is null
                """);
            parameters.Add(TextParameter("@routes", Json(batch.InboxRouteMutations.Select(m => Digest(Json(m.Route))).Distinct())));
            parameters.Add(new("@poisoned", (int)InboxRecordState.Poisoned));
        }
        await QueryKeysAsync(AppendKeys(batch).Where(k => k.Family is "summary" or "subscription" or "inbox" or "target"),
            token, false, string.Join('\n', queries), [.. parameters]).ConfigureAwait(false);
        if (batch.StartIdempotencyOperations.Count == 0 && batch.InboxRouteMutations.Count == 0) return;

        var orders = Family("inbox").Where(r => r.Instance is null && r.State == (int)InboxRecordState.Poisoned)
            .Select(r => r.Acceptance).Distinct().ToArray();
        if (orders.Length != 0)
            await QueryAsync($"""
                select {Columns} from openjson(@orders) o
                join {prefix}orcacore_workflow_records r with (forceseek(ix_orcacore_records_acceptance(family,state,acceptance)))
                    on r.family='episode' and r.state=@open and r.acceptance=convert(bigint,o.value)
                where r.acceptance is not null and r.instance_id is null
                order by r.ordinal option (force order,loop join)
                """, token, TextParameter("@orders", Json(orders)),
                new SqlParameter("@open", SqlDbType.Int) { Value = (int)DeadLetterStatus.Open }).ConfigureAwait(false);
    }

    internal Task LoadCopiesAsync(EventId id, CancellationToken token) =>
        QueryAsync($"""
            select {Columns} from {prefix}orcacore_workflow_records r
                with (forceseek(ix_orcacore_records_lane(family,lane_digest)))
            where family='target' and lane_digest=hashbytes('SHA2_256',@event) order by r.ordinal
            """, token, TextParameter("@event", id.Value));

    internal async Task LoadAcceptanceAsync(InboxAcceptance acceptance, string? start, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(acceptance);
        var envelope = acceptance.Envelope;
        var route = envelope.Route;
        var owners = new List<Guid>();
        var fanout = route.Kind is InboxRouteKinds.Subscriptions or InboxRouteKinds.DefinitionFanout;
        if (fanout)
        {
            // Duplicates retain the original audience, regardless of later registrations.
            var existing = new SqlServerWorkflowRecords(connection, transaction, prefix);
            await existing.KeysAsync([("inbox", envelope.EventId.Value)], token).ConfigureAwait(false);
            if (existing.original.Count != 0)
            {
                await LoadEventAsync().ConfigureAwait(false);
                if (original.Count == 0) throw new RoutingChangedException();
                await LoadCopiesAsync(envelope.EventId, token).ConfigureAwait(false);
                return;
            }
        }

        if (route.Kind == InboxRouteKinds.Subscriptions)
        {
            var hashes = new[] { MemberDigest(envelope.EventName, envelope.EventContractVersion, null),
                MemberDigest(envelope.EventName, envelope.EventContractVersion, envelope.CorrelationId.Value) };
            await ReserveAsync(hashes.Select(hash => ("member", hash)), token).ConfigureAwait(false);
            await LoadSubscriptionsAsync(envelope, hashes, token).ConfigureAwait(false);
            var index = new SubscriptionIndex();
            foreach (var registration in Family("subscription")) index.Add(Parse<SubscriptionRegistration>(registration.Payload));
            owners.AddRange(index.Audience(envelope).Select(member => member.Instance.Value));
        }
        else if (route.Kind == InboxRouteKinds.DefinitionFanout && route.DefinitionId is { } definition)
        {
            await ReserveAsync([("definition", definition.Value.ToString("D"))], token).ConfigureAwait(false);
            await QueryAsync($"""
                select {Columns} from {prefix}orcacore_workflow_records r
                    with (forceseek(ix_orcacore_records_lane(family,lane_digest)))
                where family='summary' and lane_digest=hashbytes('SHA2_256',@definition) order by r.ordinal
                """, token, TextParameter("@definition", definition.Value.ToString("D"))).ConfigureAwait(false);
            owners.AddRange(Family("summary").Select(row => Parse<WorkflowProjectionSnapshot>(row.Payload))
                .Where(s => s.DefinitionId.Equals(definition) && !InboxStoreRules.IsTerminal(s.Status))
                .Select(s => s.InstanceId.Value));
        }
        else if (start is not null)
        {
            await ReserveAsync([Start(start)], token).ConfigureAwait(false);
            await KeysAsync([("start", start), ("intent", start)], token).ConfigureAwait(false);
            owners.AddRange(Family("start").Select(s => Parse<StartedWorkflowIdempotencyRecord>(s.Payload).InstanceId.Value));
        }
        else if (route.InstanceId is { } instance) owners.Add(instance.Value);

        await ReserveAsync(owners.Select(Recipient), token).ConfigureAwait(false);
        await LoadEventAsync().ConfigureAwait(false);
        if (original.ContainsKey(("inbox", envelope.EventId.Value)))
        {
            if (fanout) await LoadCopiesAsync(envelope.EventId, token).ConfigureAwait(false);
            return;
        }
        if (fanout && owners.Count != 0)
        {
            // Only pending targets count towards a subscriber's delivery capacity.
            await QueryAsync($"""
                select {Columns} from openjson(@owners) o
                join {prefix}orcacore_workflow_records r with (forceseek(ix_orcacore_records_instance(family,instance_id)))
                    on r.instance_id=convert(uniqueidentifier,o.value)
                where r.family in ('checkpoint','subscription','target') and (r.family<>'target' or r.state=@received)
                order by r.ordinal option (force order,loop join)
                """, token, TextParameter("@owners", Json(owners.Distinct())),
                new SqlParameter("@received", SqlDbType.Int) { Value = (int)InboxRecordState.Received }).ConfigureAwait(false);
        }
        else if (route.InstanceId is { } direct)
            await KeysAsync([("summary", direct.Value.ToString("D"))], token).ConfigureAwait(false);

        async Task LoadEventAsync()
        {
            await ReserveAsync([("inbox", Digest(envelope.EventId.Value))], token).ConfigureAwait(false);
            await KeysAsync([("inbox", envelope.EventId.Value)], token).ConfigureAwait(false);
        }
    }

    private async Task LoadSubscriptionsAsync(DurableEventEnvelope input, string[] hashes, CancellationToken token)
    {
        // A lookup alone cannot detect a missing row. Check just this wildcard
        // and exact member against the registrations while both predicates are held.
        await QueryAsync($"""
            select {Columns} from {prefix}orcacore_workflow_records r with (forceseek)
            where family='subscription' and exists (
                select 1 from openjson(r.payload_json,'$.interests') with
                    (correlation nvarchar(max),members nvarchar(max) as json) i
                cross apply openjson(i.members) with(eventName nvarchar(max),version int) m
                where m.eventName collate Latin1_General_100_BIN2=@name and datalength(m.eventName)=datalength(@name)
                    and m.version=@version and (i.correlation is null or
                    (i.correlation collate Latin1_General_100_BIN2=@correlation and datalength(i.correlation)=datalength(@correlation))))
            order by r.ordinal
            """, token, TextParameter("@name", input.EventName), new SqlParameter("@version", input.EventContractVersion),
            TextParameter("@correlation", input.CorrelationId.Value)).ConfigureAwait(false);
        var expected = new HashSet<(Guid Instance, int Ordinal, string Name, int Version, string? Correlation, string Digest)>();
        foreach (var item in Family("subscription"))
        {
            var owner = Parse<SubscriptionRegistration>(item.Payload);
            var ordinal = 0;
            foreach (var interest in owner.Interests)
            foreach (var member in interest.Members)
            {
                if (member.EventName == input.EventName && member.Version == input.EventContractVersion &&
                    (interest.Correlation is null || interest.Correlation == input.CorrelationId.Value))
                    expected.Add((owner.Instance.Value, ordinal, member.EventName, member.Version,
                        interest.Correlation, MemberDigest(member.EventName, member.Version, interest.Correlation)));
                ordinal++;
            }
        }
        await using var command = Command($"""
            select m.instance_id,m.ordinal,m.event_name,m.version,m.correlation,convert(varchar(64),m.lookup_digest,2)
            from openjson(@hashes) h join {prefix}orcacore_subscription_members m with (forceseek)
                on m.lookup_digest=convert(binary(32),h.value,2) option (force order,loop join)
            """);
        command.Parameters.Add(TextParameter("@hashes", Json(hashes)));
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            if (!expected.Remove((reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt32(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5))))
                throw new InvalidDataException("Subscription index contains an unregistered member.");
        if (expected.Count != 0) throw new InvalidDataException("Subscription index is missing a registered member.");
    }

    internal async Task LoadAdmissionRoutesAsync(SqlServerWorkflowStateEngine.StateSnapshot preview, CancellationToken token)
    {
        var routes = preview.InboxRouteRevisions.Select(r => Json(r.Route)).ToArray();
        await ReserveAsync(preview.DefinitionFanoutTargets.Where(row => !original.ContainsKey(("target",
                Target(row.EventId.Value, row.InstanceId!.Value))))
            .Select(row => ("target", Digest(Target(row.EventId.Value, row.InstanceId!.Value)))), token).ConfigureAwait(false);
        await ReserveAsync(routes.Select(Route), token).ConfigureAwait(false);
        await KeysAsync(routes.Select(key => ("route", key)), token).ConfigureAwait(false);
        if (preview.NextInboxAcceptanceSequence == 0) return;
        await ReserveAsync([("accept", "sequence")], token).ConfigureAwait(false);
        await LoadCounterAsync(token).ConfigureAwait(false);
    }

    internal async Task LoadMatchAsync(InboxMatchRequest request, CancellationToken token)
    {
        var routes = request.Routes.Select(r => Json(r)).ToArray();
        await ReserveAsync(routes.Select(Route), token, shared: true).ConfigureAwait(false);
        await KeysAsync(routes.Select(key => ("route", key)), token).ConfigureAwait(false);
        await QueryAsync($"""
            select {Columns} from openjson(@routes) s
            join {prefix}orcacore_workflow_records r with (forceseek(ix_orcacore_records_route(family,route_digest,state)))
                on r.route_digest=convert(binary(32),s.value,2)
            where r.family in ('inbox','target') and r.route_digest is not null and r.state=@received
                and (r.instance_id is null or r.instance_id=@id)
            order by r.ordinal option (force order,loop join)
            """, token, TextParameter("@routes", Json(routes.Select(Digest))),
            new SqlParameter("@received", SqlDbType.Int) { Value = (int)InboxRecordState.Received },
            new SqlParameter("@id", request.InstanceId.Value)).ConfigureAwait(false);
    }
}
