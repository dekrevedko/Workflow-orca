# Find outbox rows with an unrecognized state

Earlier provider versions accepted any `OutboxRecordState` value in `MarkAsync` and stored it. Current providers accept only `Dispatched`, `Retryable` and `Poisoned` and return `false` for every other target. Rows written before that change can still hold an undefined value such as `999`. This guide identifies them without changing the store.

An undefined value proves neither delivery nor failure. Providers therefore leave the row alone:

- No worker claims it, sends it again, settles it or counts a new failure for it.
- `InspectForMaintenanceAsync` reports `PendingOutboxDispatch` for its instance. Archive and purge are rejected. An active instance, a pending inbox delivery or a claimed row is reported first.
- An addressed DAG notice keeps every notice for the same run, subscription and recipient, together with the expired subscription. That subscription gets no new notices and uses no live capacity. Its former recipient can still claim a healthy notice that was already waiting. Pruning continues with other subscriptions.

`Pending` and `Claimed` are ordinary stored states. A row in either state is not damaged for that reason alone.

## Before you start

1. Take a backup and work on an isolated copy where possible. The queries below only read, but they scan the whole outbox.
2. List any code that calls `MarkAsync` directly. A caller that passed `Pending` to give up a claim must call `ReleaseAsync`. A caller that passed `Claimed` to extend a lease has no replacement, because settlement never extends a lease.
3. Use an account that can only read. The queries never return the payload.

The next three sections match stores used by the current version. For a store last used by 1.0.0-rc.1, go to [Stores from 1.0.0-rc.1](#stores-from-100-rc1).

## PostgreSQL

`orcacore_outbox.state` is the only stored copy. Compare exact names, because a number or a different spelling can still parse as a valid enum value.

```sql
select o.outbox_record_id::text as record_key, o.kind, o.dispatch_attempt as attempt, o.state as raw_state,
       o.recovery_generation as generation, 'unknown-state' as finding, o.instance_id, o.dag_run_owner,
       o.dag_run_subscription_id, o.recipient_host_id, o.claimed_until
from orcacore_outbox o
where o.state not in ('Pending', 'Dispatched', 'Claimed', 'Retryable', 'Poisoned')
order by o.outbox_record_id;
```

Set `search_path` to the configured schema first, for example `set search_path to workflow;`.

## SQL Server

The JSON payload is authoritative. The columns repeat parts of it for indexing. Replace `[orcacore]` with the configured schema.

```sql
select r.key_text as record_key, coalesce(w.kind, r.lane) as kind, coalesce(w.attempt, r.attempt) as attempt,
       coalesce(s.[value], N'missing') as raw_state, coalesce(w.generation, r.generation) as generation,
       case when s.[value] is null or s.[type] <> 2 or s.[value] not in (N'0', N'1', N'2', N'3', N'4') then 'unknown-state'
            else 'copies-differ' end as finding,
       r.state as indexed_state, r.instance_id, r.subscription_id, r.recipient_id, r.claimed_until
from [orcacore].[orcacore_workflow_records] r
outer apply (select j.[value], j.[type] from openjson(r.payload_json) j where j.[key] = N'state') s
outer apply openjson(r.payload_json, '$.write')
    with (kind nvarchar(max) '$.kind', attempt int '$.dispatchAttempt', generation bigint '$.generation') w
where r.family = 'outbox'
  and (s.[value] is null or s.[type] <> 2 or s.[value] not in (N'0', N'1', N'2', N'3', N'4')
       or r.state is null or s.[value] <> convert(nvarchar(20), r.state)
       or w.kind is null or r.lane is null or w.kind <> r.lane or datalength(w.kind) <> datalength(r.lane)
       or w.attempt is null or r.attempt is null or w.attempt <> r.attempt
       or w.generation is null or r.generation is null or w.generation <> r.generation)
order by r.ordinal;
```

`copies-differ` means the payload and its indexed columns disagree. The provider reports such a row as an integrity error and commits nothing. The schema constraint normally prevents it, so also check who changed the schema or wrote to the table directly.

## InMemory

This provider keeps its rows only in the memory of the running process. Its supported port reads one known record at a time:

```csharp
var state = await outbox.GetStateAsync(recordId, cancellationToken);
var unrecognized = state.HasValue && !Enum.IsDefined(state.Value);
```

To list every row, pause the process in a debugger and evaluate this expression on the provider instance. It reads the backing dictionary without calling the provider:

```csharp
provider.outbox.Values.Where(r => !Enum.IsDefined(r.State)).Select(r => new
    { r.Write.OutboxRecordId, r.Write.Kind, r.Write.DispatchAttempt, State = (int)r.State, r.Write.Generation }).ToArray()
```

Stopping the process discards the evidence.

## Stores from 1.0.0-rc.1

The released version uses a different layout. Run these queries before you upgrade or convert the store.

On PostgreSQL the row has no generation:

```sql
select o.outbox_record_id::text as record_key, o.kind, o.dispatch_attempt as attempt, o.state as raw_state,
       'unknown-state' as finding, o.instance_id, o.dag_run_owner, o.dag_run_subscription_id, o.recipient_host_id,
       o.claimed_until
from orcacore_outbox o
where o.state not in ('Pending', 'Dispatched', 'Claimed', 'Retryable', 'Poisoned')
order by o.outbox_record_id;
```

On SQL Server one JSON document holds every row. `strict` makes the query fail instead of returning nothing if the document has another shape:

```sql
select w.record_key, w.kind, w.attempt, w.raw_state, 'unknown-state' as finding, w.instance_id, w.claimed_until
from [orcacore].[orcacore_provider_state] p
cross apply openjson(p.payload_json, 'strict $.outbox') r
cross apply openjson(r.[value]) with
    (record_key nvarchar(64) 'strict $.write.outboxRecordId', kind nvarchar(max) 'strict $.write.kind',
     attempt int 'strict $.write.dispatchAttempt', raw_state nvarchar(40) 'strict $.state',
     instance_id nvarchar(64) '$.instanceId', claimed_until datetimeoffset '$.claimedUntil') w
where p.state_key = N'workflow' and w.raw_state not in (N'0', N'1', N'2', N'3', N'4')
order by w.record_key;
```

The offline SQL Server conversion stops when it finds an unrecognized state and leaves the source store unchanged. Reconcile the row first.

## Decide what happened

1. Keep the row, its failure episodes, repair receipts and audit entries unchanged.
2. Look for proof outside the outbox: the workflow history, the receiving system or its deduplication record.
3. If the proof is conclusive, prepare a separately reviewed repair or restore for that exact record, attempt and generation. Stop every other writer to the store while it runs. OrcaCore ships no command for this step.
4. If the proof is inconclusive, leave the row as it is and escalate. Never set it to `Pending` to try again, because the receiver may already have acted on it.

After a reviewed repair, inspection, archive, purge and observer pruning resume on their normal schedule.

## Upgrade and rollback

- A store on the current layout needs no schema change, and there is no new enum value. An older store still needs its normal upgrade. This change does not rewrite existing rows. Upgrade every host of a store together under the usual [compatibility rules](../releases/1.0.0-rc.1/compatibility.md).
- A caller that relied on an invalid target now receives `false` and keeps its claim. It can still submit one valid outcome or release the claim before the lease expires.
- Rolling back restores the old behavior: invalid targets are stored again, and cleanup can delete unrecognized rows. Before a rollback, drain the writers and save this inventory with a backup. Until the current version is running again, do not archive or purge, stop any direct settlement caller, and keep every host that runs DAGs stopped. No setting turns off observer pruning, and an unsubscribe on the earlier version deletes the same groups.
