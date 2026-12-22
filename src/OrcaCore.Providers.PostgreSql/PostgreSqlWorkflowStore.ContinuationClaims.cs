namespace OrcaCore.Providers.PostgreSql;

internal sealed partial class PostgreSqlWorkflowStore
{
    // Executed after the shared continuation advisory lock. Rank only eligible
    // records, then lock their base rows in priority order. A locked first row
    // skips the entire stream, never promoting its next record to a head.
    private static string WorkerContinuationCandidates(string eligible) => $"""
        with available as materialized (
            select o.outbox_record_id as candidate_id, o.instance_id as stream_id,
                   o.worker_turn as priority, o.worker_instance_id is not null as tagged
            from orcacore_outbox o
            where {eligible} and not exists (
                select 1 from orcacore_outbox active
                where active.instance_id = o.instance_id and active.kind = any(@kinds)
                  and active.state = @claimed and active.claimed_until > coalesce(@test_now, statement_timestamp())
            )
        ), first_per_stream as (
            select distinct on (stream_id) candidate_id, stream_id, priority
            from available order by stream_id, priority, candidate_id
        ), heads as materialized (
            select h.outbox_record_id as head_id, h.instance_id as head_stream,
                   h.worker_turn as first_turn, h.worker_instance_id as head_target
            -- Pre-order the narrow keys so a limited read can stop doing base
            -- row and activation lookups as soon as enough keys are locked.
            from (select * from first_per_stream order by priority, candidate_id) r
            join orcacore_outbox h on h.outbox_record_id = r.candidate_id
            where h.instance_id = r.stream_id and h.worker_turn = r.priority and {eligible}
            order by r.priority, r.candidate_id
            limit @heads for update of h skip locked
        ), rounds as (
            select candidate_id, stream_id, priority, first_turn, head_id,
                   row_number() over (partition by stream_id order by priority, candidate_id) as turn
            from available join heads on head_stream = stream_id
            where candidate_id <> head_id and head_target is not null and tagged
        ), extras as materialized (
            select e.outbox_record_id as extra_id
            from rounds r join orcacore_outbox e on e.outbox_record_id = r.candidate_id
            where r.turn < @per_instance and e.instance_id = r.stream_id
              and e.worker_turn = r.priority and e.worker_instance_id is not null and {eligible}
            order by r.turn, r.first_turn, r.head_id
            limit least(@extras, @max_count - (select count(*) from heads))
            for update of e skip locked
        )
        select head_id as outbox_record_id from heads
        union all
        select extra_id from extras
        """;
}
