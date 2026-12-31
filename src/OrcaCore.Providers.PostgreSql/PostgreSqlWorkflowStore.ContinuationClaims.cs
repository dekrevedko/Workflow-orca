using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.PostgreSql;

internal sealed partial class PostgreSqlWorkflowStore
{
    // Executed after the shared continuation advisory lock. Rank only eligible
    // records, then lock their base rows in priority order. A locked first row
    // skips the entire stream, never promoting its next record to a head.
    // A mixed request gives non-continuations their own independent heads.
    // Direct requests retain record-ID ordering and can group untagged signals.
    // Workers require a trusted singleton visit for a legacy head.
    private static string ContinuationCandidates(string eligible, bool worker, bool continuationOnly)
    {
        // Every continuation for the same stream shares one activation in
        // this statement snapshot. Rank on the row predicates first. Check
        // authority on the ordered heads before locking and limiting them.
        // A mixed selector still needs the per-kind check before ranking.
        var checkStream = worker && continuationOnly;
        static string Activation(string alias) => $"""
            exists (select 1 from orcacore_instance_authority a
                    where a.instance_id = {alias}.instance_id and {CanExecuteSql} offset 0)
            """;
        // Keep the indexed lookup correlated. Flattening this join permits
        // a hash plan that decodes the JSON of every historical authority.
        var head = checkStream
            ? $"""
              cross join lateral (
                  select h.outbox_record_id, h.instance_id, h.kind, h.worker_instance_id
                  from orcacore_outbox h
                  where h.outbox_record_id = r.candidate_id and h.instance_id = r.stream_id
                    and h.worker_turn = r.expected_turn and {eligible} and {Activation("h")}
                  offset 0
              ) h
              """
            : $"""
              join orcacore_outbox h on h.outbox_record_id = r.candidate_id
              where h.instance_id = r.stream_id and h.worker_turn = r.expected_turn and {eligible}
              """;
        return $"""
        with available as materialized (
            select o.outbox_record_id as candidate_id, o.instance_id as stream_id,
                   case when o.kind <> '{OutboxKinds.Continue}' then o.outbox_record_id end as standalone,
                   o.worker_turn as expected_turn, {(worker ? "o.worker_turn" : "0::bigint")} as priority,
                   {(worker ? "o.worker_instance_id is not null" : "true")} as can_group
            from orcacore_outbox o
            where {eligible} and ({(continuationOnly ? "" : $"o.kind <> '{OutboxKinds.Continue}' or ")}not exists (
                select 1 from orcacore_outbox active
                where active.instance_id = o.instance_id and active.kind = '{OutboxKinds.Continue}'
                  and active.state = @claimed and active.claimed_until > coalesce(@test_now, statement_timestamp())
            ))
        ), first_per_stream as (
            select distinct on (stream_id, standalone) candidate_id, stream_id, priority, expected_turn
            from available order by stream_id, standalone, priority, candidate_id
        ), heads as materialized (
            select h.outbox_record_id as head_id, h.instance_id as head_stream,
                   r.priority as first_turn, h.kind = '{OutboxKinds.Continue}'
                   {(worker ? "and h.worker_instance_id is not null" : "")} as grouped_head
            -- Pre-order the narrow keys so a limited read can stop doing base
            -- row and activation lookups as soon as enough keys are locked.
            from (select * from first_per_stream order by priority, candidate_id) r
            {head}
            order by r.priority, r.candidate_id
            limit @heads for update of h skip locked
        ), rounds as (
            select candidate_id, stream_id, expected_turn, first_turn, head_id,
                   row_number() over (partition by stream_id order by priority, candidate_id) as turn
            from available join heads on head_stream = stream_id
            where standalone is null and candidate_id <> head_id and grouped_head and can_group
        ), extras as materialized (
            select e.outbox_record_id as extra_id
            from rounds r join orcacore_outbox e on e.outbox_record_id = r.candidate_id
            where r.turn < @per_instance and e.instance_id = r.stream_id
              and e.worker_turn = r.expected_turn and e.kind = '{OutboxKinds.Continue}'
              {(worker ? "and e.worker_instance_id is not null" : "")} and {eligible}
              {(checkStream ? "and " + Activation("e") : "")}
            order by r.turn, r.first_turn, r.head_id
            limit least(@extras, @max_count - (select count(*) from heads))
            for update of e skip locked
        )
        select head_id as outbox_record_id from heads
        union all
        select extra_id from extras
        """;
    }
}
