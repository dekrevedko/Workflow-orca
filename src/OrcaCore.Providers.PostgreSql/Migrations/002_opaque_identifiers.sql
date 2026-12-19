-- Opaque application identifiers may exceed a B-tree entry. Hash exclusion
-- constraints recheck text equality against the full row, including collisions.
-- Acceptance order remains numeric and independent of the event ID.
alter table orcacore_inbox_fanout_targets add column root_sequence bigint;
update orcacore_inbox_fanout_targets t set root_sequence = i.acceptance_sequence
    from orcacore_inbox i where t.event_id = i.event_id;
alter table orcacore_inbox_fanout_targets
    alter column root_sequence set not null,
    drop constraint orcacore_inbox_fanout_targets_event_id_fkey,
    drop constraint orcacore_inbox_fanout_targets_pkey;
alter table orcacore_inbox
    drop constraint orcacore_inbox_pkey,
    add primary key (acceptance_sequence),
    add constraint orcacore_inbox_event_identity exclude using hash (event_id with =);
alter table orcacore_inbox_fanout_targets
    add foreign key (root_sequence) references orcacore_inbox (acceptance_sequence),
    add primary key (root_sequence, instance_id);

alter table orcacore_inbox_routes
    drop constraint orcacore_inbox_routes_pkey,
    add constraint orcacore_route_identity exclude using hash (route_key with =);
alter table orcacore_start_idempotency
    drop constraint orcacore_start_idempotency_pkey,
    add constraint orcacore_start_identity exclude using hash (idempotency_key with =);
alter table orcacore_pending_start_intents
    drop constraint orcacore_pending_start_intents_pkey,
    add constraint orcacore_intent_identity exclude using hash (start_idempotency_key with =);

drop index ix_orcacore_inbox_pending_route_order;
drop index ix_orcacore_inbox_received_order;
drop index ix_orcacore_inbox_handoff_retry;
drop index ix_orcacore_inbox_pending_start;
drop index ix_orcacore_inbox_fanout_pending_route_order;
drop index ix_orcacore_inbox_fanout_received_order;
drop index ix_orcacore_inbox_fanout_handoff_retry;
drop index ix_orcacore_active_wait_lookup;

create index ix_orcacore_inbox_pending_route_order on orcacore_inbox using hash (route_key);
create index ix_orcacore_inbox_received_order on orcacore_inbox (state, acceptance_sequence)
    include (handoff_failure_count, handoff_retry_not_before);
create index ix_orcacore_inbox_handoff_retry on orcacore_inbox (state, handoff_retry_not_before, acceptance_sequence)
    where handoff_failure_count > 0;
create index ix_orcacore_inbox_pending_start on orcacore_inbox using hash (start_idempotency_key);
create index ix_orcacore_inbox_fanout_pending_route_order on orcacore_inbox_fanout_targets using hash (route_key);
create index ix_orcacore_inbox_fanout_received_order on orcacore_inbox_fanout_targets (state, acceptance_sequence, instance_id)
    include (handoff_failure_count, handoff_retry_not_before);
create index ix_orcacore_inbox_fanout_handoff_retry on orcacore_inbox_fanout_targets
    (state, handoff_retry_not_before, acceptance_sequence, instance_id) where handoff_failure_count > 0;
create index if not exists ix_orcacore_fanout_event on orcacore_inbox_fanout_targets using hash (event_id);
create index ix_orcacore_active_wait_lookup on orcacore_active_wait_projections using hash (correlation_id);
