create table {{schema}}.[orcacore_provider_state] (
    [state_key] nvarchar(128) not null,
    [state_revision] bigint not null,
    [payload_format] int not null,
    [payload_json] nvarchar(max) not null,
    [updated_at] datetimeoffset(7) not null,
    constraint [pk_orcacore_provider_state] primary key ([state_key]),
    constraint [ck_orcacore_provider_state_revision] check ([state_revision] >= 0),
    constraint [ck_orcacore_provider_state_payload_format] check ([payload_format] = 2),
    constraint [ck_orcacore_provider_state_payload_json] check (isjson([payload_json]) = 1),
    constraint [ck_orcacore_provider_state_key] check (
        [state_key] collate Latin1_General_100_BIN2 in (N'resource-pools', N'resource-governance')
        and datalength([state_key]) = 2 * len([state_key]))
);

create table {{schema}}.[orcacore_contract_bindings] (
    key_digest binary(32) not null primary key,
    key_bytes varbinary(max) not null,
    canonical nvarchar(max) not null
);

-- DAG run aggregate: complete first-create schema; no runtime upgrade path.
create table {{schema}}.[dag_runs] (
    run_id uniqueidentifier primary key,
    start_key_digest char(64) collate Latin1_General_100_BIN2 not null unique check (len(start_key_digest) = 64 and start_key_digest not like '%[^0-9a-f]%'),
    start_key_text nvarchar(max) collate Latin1_General_100_BIN2 not null,
    creation_sequence bigint identity(1,1) not null unique,
    version bigint not null check (version >= 1),
    definition_id nvarchar(450) collate Latin1_General_100_BIN2 not null,
    definition_version bigint not null check (definition_version > 0),
    definition_fingerprint char(64) collate Latin1_General_100_BIN2 not null check (len(definition_fingerprint) = 64 and definition_fingerprint not like '%[^0-9A-F]%'),
    state nvarchar(64) collate Latin1_General_100_BIN2 not null check (state in ('Running','CancellationRequested','Succeeded','Failed','Cancelled','IntegrityFault')),
    last_operational_at datetimeoffset(7) not null,
    is_stuck bit not null default 0,
    last_progress_at datetimeoffset(7) not null,
    graph_payload varbinary(max) not null,
    input_payload varbinary(max) not null,
    checkpoint_payload varbinary(max) not null,
    checkpoint_sha256 char(64) collate Latin1_General_100_BIN2 not null check (len(checkpoint_sha256) = 64 and checkpoint_sha256 not like '%[^0-9a-f]%'),
    created_at datetimeoffset(7) not null,
    updated_at datetimeoffset(7) not null,
    completed_at datetimeoffset(7) null,
    owner_id uniqueidentifier null,
    owner_fence bigint not null default 0 check (owner_fence >= 0),
    lease_request_id uniqueidentifier null,
    lease_granted_at datetimeoffset(7) null,
    lease_expires_at datetimeoffset(7) null,
    lease_hard_deadline datetimeoffset(7) null,
    check ((owner_id is null and lease_request_id is null and lease_granted_at is null and lease_expires_at is null and lease_hard_deadline is null) or (owner_id is not null and lease_request_id is not null and lease_granted_at is not null and lease_expires_at is not null and lease_hard_deadline is not null and owner_fence > 0 and lease_expires_at <= lease_hard_deadline and lease_hard_deadline = dateadd(second,15,lease_granted_at)))
);
create index ix_dag_runs_recovery on {{schema}}.[dag_runs] (state,creation_sequence);

create table {{schema}}.[dag_run_events] (
    run_id uniqueidentifier not null references {{schema}}.[dag_runs](run_id),
    stream_version bigint not null check (stream_version > 0),
    operation_id uniqueidentifier not null,
    record_kind nvarchar(64) collate Latin1_General_100_BIN2 not null check (record_kind in ('dag-run-created-v1','dag-node-input-admitted-v1','dag-node-mapping-failed-v1','dag-child-terminal-joined-v1','dag-run-cancellation-requested-v1','dag-run-terminal-v1','dag-run-integrity-faulted-v1','dag-run-poison-reconciled-v1')),
    record_version int not null check (record_version = 1),
    payload varbinary(max) not null,
    checksum char(64) collate Latin1_General_100_BIN2 not null check (len(checksum) = 64 and checksum not like '%[^0-9a-f]%'),
    created_at datetimeoffset(7) not null,
    primary key (run_id,stream_version)
);

create table {{schema}}.[dag_run_operations] (
    run_id uniqueidentifier not null references {{schema}}.[dag_runs](run_id),
    operation_id uniqueidentifier not null,
    operation_fingerprint char(64) collate Latin1_General_100_BIN2 not null check (len(operation_fingerprint) = 64 and operation_fingerprint not like '%[^0-9a-f]%'),
    result_version bigint not null check (result_version > 0),
    receipt_payload varbinary(max) not null,
    primary key (run_id,operation_id)
);

create table {{schema}}.[dag_run_nodes] (
    run_id uniqueidentifier not null references {{schema}}.[dag_runs](run_id),
    ordinal int not null check (ordinal >= 0),
    node_id nvarchar(450) collate Latin1_General_100_BIN2 not null,
    binding_payload varbinary(max) not null,
    dependencies_payload varbinary(max) not null,
    state nvarchar(64) collate Latin1_General_100_BIN2 not null check (state in ('Pending','Ready','StartAuthorized','CancellationRequested','Succeeded','Failed','Cancelled','DependencyBlocked')),
    child_id uniqueidentifier null,
    input_present bit not null,
    input_bytes varbinary(max) null,
    input_contract nvarchar(max) collate Latin1_General_100_BIN2 null,
    input_codec nvarchar(max) collate Latin1_General_100_BIN2 null,
    input_fingerprint char(64) collate Latin1_General_100_BIN2 null check (len(input_fingerprint) = 64 and input_fingerprint not like '%[^0-9A-F]%'),
    check ((input_present = 0 and input_bytes is null and input_contract is null and input_codec is null and input_fingerprint is null) or (input_present = 1 and input_bytes is not null and input_contract is not null and input_codec = 'orcacore-json-v1' and input_fingerprint is not null)),
    output_present bit not null,
    output_bytes varbinary(max) null,
    output_contract nvarchar(max) collate Latin1_General_100_BIN2 null,
    output_codec nvarchar(max) collate Latin1_General_100_BIN2 null,
    output_fingerprint char(64) collate Latin1_General_100_BIN2 null check (len(output_fingerprint) = 64 and output_fingerprint not like '%[^0-9A-F]%'),
    check ((output_present = 0 and output_bytes is null and output_contract is null and output_codec is null and output_fingerprint is null) or (output_present = 1 and output_bytes is not null and output_contract is not null and output_codec = 'orcacore-json-v1' and output_fingerprint is not null)),
    failure_code nvarchar(max) collate Latin1_General_100_BIN2 null,
    ready_at datetimeoffset(7) null,
    started_at datetimeoffset(7) null,
    completed_at datetimeoffset(7) null,
    primary key (run_id,ordinal),
    unique(run_id,node_id)
);
create unique index uq_dag_run_child on {{schema}}.[dag_run_nodes] (child_id) where child_id is not null;
create index ix_dag_run_nodes_state on {{schema}}.[dag_run_nodes] (run_id,state,ordinal);

create table {{schema}}.[dag_run_lease_requests] (
    run_id uniqueidentifier not null references {{schema}}.[dag_runs](run_id),
    request_id uniqueidentifier not null,
    queue_sequence bigint identity(1,1) not null unique,
    owner_id uniqueidentifier not null,
    purpose nvarchar(64) collate Latin1_General_100_BIN2 not null check (purpose in ('Admission','ChildJoin','RunCancellation','IntegrityReconciliation')),
    state nvarchar(64) collate Latin1_General_100_BIN2 not null check (state in ('Waiting','Granted','Consumed')),
    wait_expires_at datetimeoffset(7) not null,
    granted_at datetimeoffset(7) null,
    lease_expires_at datetimeoffset(7) null,
    hard_deadline datetimeoffset(7) null,
    granted_token bigint null check (granted_token > 0),
    append_committed bit not null default 0,
    primary key (run_id,request_id)
);
create unique index uq_dag_live_owner on {{schema}}.[dag_run_lease_requests] (run_id,owner_id) where state in ('Waiting','Granted');
create index ix_dag_run_queue on {{schema}}.[dag_run_lease_requests] (run_id,state,queue_sequence,wait_expires_at);

create table {{schema}}.[dag_run_subscriptions] (
    subscription_id uniqueidentifier primary key,
    recipient_host_id uniqueidentifier not null,
    run_id uniqueidentifier not null references {{schema}}.[dag_runs](run_id),
    after_version bigint not null check (after_version >= 0),
    lease_expires_at datetimeoffset(7) not null
);
create index ix_dag_run_subscriptions_expiry on {{schema}}.[dag_run_subscriptions] (lease_expires_at,run_id);
create index ix_dag_run_subscriptions_run on {{schema}}.[dag_run_subscriptions] (run_id,recipient_host_id);

create table {{schema}}.[orcacore_execution_store] (
    singleton bit not null primary key check (singleton = 1),
    incarnation uniqueidentifier not null,
    protocol int not null check (protocol = 2)
);
insert into {{schema}}.[orcacore_execution_store] values (1, newid(), 2);
create table {{schema}}.[orcacore_instance_authority] (
    instance_id uniqueidentifier not null primary key,
    recover_at datetimeoffset(7) null,
    payload nvarchar(max) null
);
create index ix_orcacore_instance_recovery on {{schema}}.[orcacore_instance_authority]
    (recover_at, instance_id) where recover_at is not null;

create table {{schema}}.[orcacore_stream_heads] (
    instance_id uniqueidentifier not null primary key,
    stream_version bigint not null check (stream_version >= 0)
);

create table {{schema}}.[orcacore_stream_events] (
    instance_id uniqueidentifier not null,
    stream_version bigint not null check (stream_version > 0),
    event_type nvarchar(max) collate Latin1_General_100_BIN2 not null,
    payload nvarchar(max) not null,
    primary key (instance_id, stream_version),
    constraint fk_orcacore_stream_events_head foreign key (instance_id)
        references {{schema}}.[orcacore_stream_heads](instance_id)
);

-- OPENJSON retains unbounded lane text and distinguishes a missing claim from an explicit null.
-- Require each indexed coordinate once with its expected JSON type. No nullable comparison can pass alone.
GO
create function {{schema}}.[orcacore_work_coordinates] (
    @payload nvarchar(max), @instance uniqueidentifier, @record uniqueidentifier, @state int,
    @lane nvarchar(max), @turn bigint, @until datetimeoffset(7)
) returns bit with schemabinding
as
begin
    declare @valid bit;
    select @valid = case when count(*) = 5
        and count(case when [key] = N'instanceId' and [type] = 1 and datalength([value]) = 72
            and try_convert(uniqueidentifier, [value]) = @instance then 1 end) = 1
        and count(case when [key] = N'state' and [type] = 2 and try_convert(int, [value]) = @state then 1 end) = 1
        and count(case when [key] = N'workerTurn' and [type] = 2 and try_convert(bigint, [value]) = @turn then 1 end) = 1
        and count(case when [key] = N'claimedUntil' and (([type] = 0 and @until is null)
            or ([type] = 1 and try_convert(datetimeoffset(7), [value], 127) = @until)) then 1 end) = 1
        and count(case when [key] = N'write' and [type] = 5 then 1 end) = 1
        then 1 else 0 end
    from openjson(@payload)
    where [key] in (N'instanceId', N'state', N'workerTurn', N'claimedUntil', N'write')
        and datalength([key]) = 2 * len([key]);
    if @valid = 0 return 0;

    select @valid = case when count(*) = 2
        and count(case when [key] = N'outboxRecordId' and [type] = 1 and datalength([value]) = 72
            and try_convert(uniqueidentifier, [value]) = @record then 1 end) = 1
        and count(case when [key] = N'kind' and [type] = 1 and datalength([value]) = datalength(@lane)
            and [value] collate Latin1_General_100_BIN2 = @lane then 1 end) = 1
        then 1 else 0 end
    from openjson(@payload, '$.write')
    where [key] in (N'outboxRecordId', N'kind') and datalength([key]) = 2 * len([key]);
    return @valid;
end;
GO

create table {{schema}}.[orcacore_workflow_records] (
    family varchar(20) collate Latin1_General_100_BIN2 not null,
    key_digest binary(32) not null,
    key_text nvarchar(max) collate Latin1_General_100_BIN2 not null,
    ordinal bigint identity(1,1) not null unique,
    instance_id uniqueidentifier null,
    record_id uniqueidentifier null,
    state int null,
    lane nvarchar(max) collate Latin1_General_100_BIN2 null,
    lane_digest as convert(binary(32), hashbytes('SHA2_256', lane)) persisted,
    worker_instance uniqueidentifier null,
    writer_key nvarchar(max) collate Latin1_General_100_BIN2 null,
    destination nvarchar(max) collate Latin1_General_100_BIN2 null,
    due_at datetimeoffset(7) null,
    claimed_until datetimeoffset(7) null,
    worker_turn bigint null check (worker_turn >= 0),
    generation bigint null check (generation >= 0),
    attempt int null check (attempt >= 0),
    timer_attempt uniqueidentifier null,
    recipient_id uniqueidentifier null,
    subscription_id uniqueidentifier null,
    route_digest binary(32) null,
    start_digest binary(32) null,
    acceptance bigint null check (acceptance >= 0),
    revision bigint not null default 0 check (revision >= 0),
    payload_json nvarchar(max) not null,
    primary key (family, key_digest),
    constraint ck_orcacore_record_identity check (key_digest = hashbytes('SHA2_256', key_text)),
    constraint ck_orcacore_record_family check (
        datalength(family) = len(family) and family in (
            'inbox','target','route','start','intent','outbox','dispatch','projection',
            'history','summary','checkpoint','timer','subscription','episode','receipt','audit')),
    constraint ck_orcacore_record_payload check (isjson(payload_json, value) = 1),
    constraint ck_orcacore_work_coordinates check (
        case when family = 'outbox' then {{schema}}.[orcacore_work_coordinates](
            payload_json, instance_id, record_id, state, lane, worker_turn, claimed_until) else 1 end = 1)
);
create index ix_orcacore_records_instance on {{schema}}.[orcacore_workflow_records]
    (family, instance_id, state, ordinal) include (record_id, claimed_until);
create index ix_orcacore_records_membership on {{schema}}.[orcacore_workflow_records]
    (family, instance_id, ordinal) include (lane_digest, record_id) where family = 'outbox';
create index ix_orcacore_records_lane on {{schema}}.[orcacore_workflow_records]
    (family, lane_digest, state, due_at, ordinal) include (worker_turn, record_id, worker_instance, instance_id, claimed_until);
create index ix_orcacore_records_worker on {{schema}}.[orcacore_workflow_records]
    (family, worker_instance, state, claimed_until, worker_turn) include (record_id, due_at, lane_digest, instance_id);
create index ix_orcacore_records_record on {{schema}}.[orcacore_workflow_records]
    (family, record_id, ordinal) where record_id is not null;
create index ix_orcacore_records_route on {{schema}}.[orcacore_workflow_records]
    (family, route_digest, state, acceptance, ordinal) where route_digest is not null;
create index ix_orcacore_records_start on {{schema}}.[orcacore_workflow_records]
    (family, start_digest, ordinal) where start_digest is not null;
create index ix_orcacore_records_recipient on {{schema}}.[orcacore_workflow_records]
    (family, recipient_id, subscription_id, instance_id) where recipient_id is not null;
create index ix_orcacore_records_acceptance on {{schema}}.[orcacore_workflow_records]
    (family, state, acceptance, ordinal) where acceptance is not null;
create index ix_orcacore_records_expiry on {{schema}}.[orcacore_workflow_records]
    (family, state, claimed_until, due_at, ordinal) include (record_id, worker_turn, instance_id, worker_instance);
create index ix_orcacore_records_due on {{schema}}.[orcacore_workflow_records]
    (family, state, due_at, ordinal) include (record_id, worker_turn, claimed_until, instance_id, worker_instance);

create table {{schema}}.[orcacore_subscription_members] (
    instance_id uniqueidentifier not null,
    ordinal int not null check (ordinal >= 0),
    event_name nvarchar(max) collate Latin1_General_100_BIN2 not null,
    version int not null check (version > 0),
    correlation nvarchar(max) collate Latin1_General_100_BIN2 null,
    lookup_digest binary(32) not null,
    primary key (instance_id, ordinal)
);
create unique index ix_orcacore_members_lookup on {{schema}}.[orcacore_subscription_members]
    (lookup_digest, instance_id);

create table {{schema}}.[orcacore_acceptance] (
    singleton bit not null primary key check (singleton = 1),
    high_water bigint not null check (high_water >= 0)
);
insert into {{schema}}.[orcacore_acceptance] values (1, 0);
create sequence {{schema}}.[orcacore_worker_turn] as bigint start with 1 increment by 1 minvalue 1 no cycle no cache;

-- Imported stores stay inaccessible until a separate offline transaction publishes the reconciliation proof.
create table {{schema}}.[orcacore_activation] (
    singleton bit not null primary key check (singleton = 1),
    incarnation uniqueidentifier not null,
    target_object int not null,
    target_schema sysname not null,
    target_database sysname not null,
    journal_digest binary(32) not null,
    shape_digest binary(32) not null,
    source_incarnation uniqueidentifier null,
    source_digest binary(32) null,
    reconciliation_digest binary(32) null,
    seal binary(32) null,
    constraint ck_orcacore_activation check (
        (source_incarnation is null and source_digest is null and reconciliation_digest is null and seal is not null)
        or (source_incarnation is not null and source_incarnation <> incarnation and source_digest is not null and
            ((reconciliation_digest is null and seal is null) or (reconciliation_digest is not null and seal is not null))))
);

create table {{schema}}.[orcacore_ordinary_budgets] (
    resource_key binary(32) not null primary key,
    payload nvarchar(max) not null
);

create table {{schema}}.[orcacore_ordinary_waits] (
    wait_id uniqueidentifier not null primary key,
    instance_id uniqueidentifier not null,
    resource_key binary(32) not null,
    class_key binary(32) not null,
    class_limit integer null,
    queue_seq bigint not null,
    due_at datetimeoffset(7) not null
);
create unique index ix_ordinary_fifo on {{schema}}.[orcacore_ordinary_waits] (resource_key, class_key, queue_seq);
create index ix_ordinary_due on {{schema}}.[orcacore_ordinary_waits] (due_at, instance_id);
create index ix_ordinary_instance on {{schema}}.[orcacore_ordinary_waits] (instance_id, due_at);
