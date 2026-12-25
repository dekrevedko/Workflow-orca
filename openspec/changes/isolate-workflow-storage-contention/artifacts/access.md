# SQL Server storage and qualification map

Use a private candidate branch from the reviewed pool checkpoint. The integration branch and its normal packages stay on the predecessor through qualification. Do not publish candidate binaries or switch existing endpoints. Integrate the entire branch only after the complete provider, conversion procedure and registration gates pass.

## Read and write sets

Use one current row per logical item. Keep immutable facts ordered separately. Preserve nested protocol payloads where only the containing record can change them. Bytes inside an envelope belong to that envelope. The typed columns are an index into the authoritative record and must match on extraction.

| Source | Target key and order | Readers, writers and exclusions |
| --- | --- | --- |
| Streams | Instance head, facts by instance and contiguous position | Workflow and DAG creators reserve the same aggregate. Authority protects append, checkpoint, cancellation, protected returns, zero-fact commits and maintenance. Tail reads seek by instance and lower bound. Only explicit purge can delete history. |
| Checkpoints | One per instance | Commit with head. Activation repair prefers the latest checkpoint, then the first fact only when the checkpoint is absent. Governance looks up only the required proof. |
| StartIdempotency, StartIntents | Separate namespaces, same exact start key | Start, lookup, pending materialization, start-or-deliver and deduplication under ordered reservations. Preserve input bytes. |
| Inbox, DefinitionFanoutTargets, InboxRouteRevisions | Event, event and target, canonical route | Event admission, duplicate check, snapshot, handoff, typed subscriptions, failure and redrive. Protect frozen membership including an empty set and exact revision before deciding. |
| NextInboxAcceptanceSequence | Durable high-water mark | Advance in the acceptance transaction. No inference from the maximum surviving row. |
| Subscriptions, Summaries | One per instance | Wait registration, imported projections, termination, routing, fanout and maintenance. Preserve correlation wildcard and exact text as different values. |
| Projections, History, Dispatched | Ordered evidence with independent row identities | Append, dispatch and explicit retention. Keep repeated writes and original order. Resolve history ownership through each projection. |
| Outbox | Stable ID, stream, lane, eligibility, expiry, generation and turn | Append, worker selection, observer creation and pruning, disposition, repair and recovery. Check live continuations before skipping locked candidates. Preserve FIFO order and the permanent rejection of stale handles. |
| Timers | Timer ID, instance, due, expiry and attempt | Schedule, fire and settle only the exact attempt. Check foreign-instance reuse before mutation. |
| Recovery.Episodes, Receipts, Audit | Episode ID, receipt ID and ordered audit | Include transitions with an empty claim result. Retain failed delivery details and operator evidence across recovery and maintenance. |
| Authority, execution store and catalog | Existing instance, incarnation and binding keys | Shared identity pin, matching digest exclusion before authority. Preserve provider time floor and exact canonical bytes. |
| DAG runs, operations, facts, leases, observers and receipts | Existing keys plus shared aggregate reservation and indexed notification rows | Service, verified inventory, explicit repair, duties and pressure retain one transaction with workflow checks. |
| Resource pools and governance | Separate existing documents | Pool observation stays read-only. Preserve partition atomicity, proof checks and PR-017 restart behavior. |

## Qualification consumers

Exercise SQL Server provider infrastructure, initialization and native faults, database restart, dead letters, subscriptions, worker selection, governance, and DAG verification and repair. Include the shared provider certification frames. Replace workflow document trigger and inspection assumptions with the actual target operations. Pool and governance checks continue against their documents. Never create a dummy workflow row to satisfy an obsolete test.

## Missing authority comparison

[Cold.cs](lab/Cold.cs) runs as the Layout program in the standalone exported Testcontainers harness. Run it against SQL Server 2022 with serializable transactions on an empty clustered primary key. The first connection inserts a key and keeps the transaction open. The second submits either the same or a distinct key. A third observes the blocking session. [All 18 paired samples](cold.json) agreed within each group.

| Strategy | Distinct key completed before release | Same key outcome |
| --- | --- | --- |
| Update and hold the missing range | 0/3, LCK_M_RS_U | 3/3 original owner after waiting |
| Keyed transaction lock, exact read and insert | 3/3 | 3/3 original owner after waiting |
| Insert first | 3/3 | 3/3 error 2627 with rollback and reread |

Choose keyed exclusion. Duplicate-key recovery would require replaying all earlier reservations after a known rollback, including catalog and authority decisions. A transport fault during commit does not establish rollback. The primary key remains the last line of defense. This comparison isolates the statement and does not certify the complete provider.

## Transaction domains

- Keep the existing SQL Server transaction lifetime and lock and operation budgets. Use a shared admission lock for scoped operations. Global maintenance takes it exclusively before acquiring dependent rows. Bind the physical lock name to the database-local object ID in the active schema. Qualify names with quoted schema. Distinct schemas must not contend and SQL aliases for one object must agree.
- Pin the catalog and reserve wait bindings before authority. Sort cross-stream starts, event and route keys by exact digest bytes. Use transaction application locks for absent keys and read committed exact probes after reservation. Protect append and DAG creation with the same aggregate mutex. Authority reads recheck the owner, time, epoch, control and store. Preserve typed authority recover-at probes and their existing ordering.
- Keep relational heads and an immutable fact table with a head foreign key. Store one independently keyed row per other logical record with the original exact key, its SHA-256 digest, instance, stable record identity where available, selector metadata, revision and JSON payload. Use ordinal text with explicit length for identity. Reject digest collisions. Lane, instance, status, expiry and acceptance indexes keep selectors away from stream history. Validate payload coordinates on load. Use a sequence to rotate worker turns without updating a shared singleton. Use a locked counter for acceptance where commit order matters.
- Read an append's current head, checkpoint lineage, summary, subscriptions, directly referenced records, associated pending deliveries, route revisions and recovery dependencies. Record new facts only, without deserializing old ones. Changes to routing, inbox acceptance, redrive and fanout protect matching predicates across preparation and commit. Do not silently overwrite conflicting state. Resolve a conflict under exclusion or roll back the whole attempt.
- Keep selectors short and separated from writers. Retain the existing common provider eligibility and grouping rules, hydrate only candidate work and required repair records. A locked continuation member excludes its stream from this scheduling pass. Read provider time after exclusion, rotate only granted attempts, and predicate updates on the original revision. An affected-row mismatch fails the transaction. Settlement revalidates attempt, generation and current authority. Prior receipt identities and original byte payloads survive.

## Completeness and contention checks from review

1. Use the same physical object, purpose and key for both absent and present values. Order pin, catalog, route predicates, starts, events, aggregate, authority, records, governance partition and claim rows consistently. Every participant, including DAG, projection import, direct authority calls and cleanup, follows the same order for the keys it uses. Do not scan a missing key under a serializable range lock after reserving it. Predicate discovery confers no access. Recompute under the reservation and roll back on drift.
2. Project subscription interests to separate members keyed by event, version, explicit nullable correlation and instance. Reserve both wildcard and exact predicates and definition audience, including empty sets. Membership changes, target retirement, fanout and redrive must include the complete affected set and pending capacity. Store both the original binding and derived keys. Preserve the exact start envelope and project its pending key for start materialization. Serialize the acceptance counter only for actual admission. Check derived routes for unbound failures and promoted pending starts.
3. Use the common continuation fence for direct, mixed, legacy and grouped selectors. Verify the live set on the persisted stream including rows with missing or mismatched worker coordinates. Bind worker execution, version, partition and readers from the indexed authority ID and current manifest, then compare destination, writer compatibility, retry, recipient and generation from work records. A missing activation requires repair and a new selection. A failed redrive may still write an audit on an empty result. Do not infer a head from the length of a loaded tail, a high-water mark from retained records or a capacity count from an incomplete set.
4. [Prefix.cs](lab/Prefix.cs) exercises a covering eligibility index followed by a separate locking probe. Reserve eligible identities, skip locked payload rows, then exclude a stream in its entirety if any known member could not be read. Rank only complete streams. With an update or exclusive lock on either the head or sibling, the other stream won in all four cases. [Results](prefix.json) isolate this mechanism. An in-flight write that changes the index itself may still delay discovery. Confirm end-to-end behavior separately, including a backlog of incompatible work, and retain the normal timeout and error contract.

### Physical names for the candidate

| Name within the provider schema | Purpose and key |
| --- | --- |
| orcacore_stream_heads | instance_id uniqueidentifier PK, stream_version bigint |
| orcacore_stream_events | instance_id FK, stream_version bigint, event_type nvarchar, payload nvarchar(max), composite PK on instance and version |
| orcacore_workflow_records | family varchar(20) BIN2, key_digest binary(32) SHA-256 of UTF-16LE key_text, key_text nvarchar(max) BIN2, ordinal bigint identity, instance_id uniqueidentifier, record_id uniqueidentifier, state int, lane nvarchar(max) BIN2 with an indexed binary digest, worker_instance uniqueidentifier, writer_key and destination nvarchar(max) BIN2, due_at and claimed_until datetimeoffset(7), worker_turn bigint, generation bigint, attempt int, timer_attempt uniqueidentifier, recipient_id and subscription_id uniqueidentifier, route_digest and start_digest binary(32), acceptance bigint, revision bigint, payload_json nvarchar(max). Composite PK on family and digest, ordinal provides a stable tie-break. |
| orcacore_subscription_members | per-instance ordinal mapped to event, version and nullable correlation lookup |
| orcacore_acceptance | single high-water counter |
| orcacore_worker_turn | sequence for newly enqueued work and claim rotation |
| orcacore_activation | store and schema-bound activation and conversion evidence |

Families use the names inbox, target, route, start, intent, outbox, dispatch, projection, history, summary, checkpoint, timer, subscription, episode, receipt and audit. The engine retains a transaction-local view for validation. Ordered list items receive separate storage keys. Event, checkpoint, and typed row payloads remain independently addressable. Use JSON arrays of ordered strings as unambiguous compound keys with escaped boundaries. Compare original text and byte lengths even after matching digests. A business UUID uses lowercase hyphenated text. Opaque user keys retain exact length, trailing spaces and case.

Prefix.cs uses ordinary read committed isolation. Its complete locking probe is limited to this three-row demonstration. The provider must use bounded indexed pages, refill beyond blocked and incompatible streams, exclude incomplete streams and recheck current head, lease and time under lock without update-locking the entire queue. Verify changes to the covering index in addition to base-row locks. Exercise locking read committed and read committed snapshot or diagnose a configured unsupported mode before accepting work.

## Native fault and restart crosswalk

| Predecessor cut | Candidate mutation and match | Independent observations |
| --- | --- | --- |
| p01_cut workflow document revision | Trigger the tagged session on the addressed stream head or event insert for an append, or the actual family and stable ID insert or revision transition for inbox, projection, timer and outbox work | Compare the native frame, including original payloads, prior and candidate versions, all dependent records and authority. Preserve the observed blocking edge, interrupted call and exact retry. |
| p01_cut governance and pause_writer pool observations | Keep the tagged change on orcacore_provider_state for resource-governance or resource-pools with exact prior revision and successor | Confirm only the intended resource document changed, grant and release evidence agree and workflow obligations remain complete. |
| p01_cut DAG and mutation controls | Match the tagged DAG operation and projected run version. Corrupt the DAG operation resultVersion, the workflow summary errorSummary and outbox write payload in their exact target rows. | Require independent native frame checks to detect each change even when identifiers and counts remain equal. |
| p04_cut workflow revision and JSON search | Match the tagged candidate's instance_id and expected next position in orcacore_stream_events on insert. Move both P04 command interception and its statement assertion off @key and @payload to that same targeted mutation. | Use fresh connections after actual database restart. Read head, ordered events, checkpoint, bindings, projections, work, timer, inbox, receipts, authority and remaining documents. Require identical pre-crash and post-restart frames, candidate absent through final recovery, no early reclaim, only the original seed reclaimed at expiry with an incremented attempt, stale completion fenced and canary preserved. Preserve migration and activation identity. |
| abort_recovery document update | Throw 51001 after insertion or change of the applicable episode, receipt or audit record of the failing command | Read the ordered native records before and after the rollback, including original inbox body, sequence, episode, receipt and audit. Check durable success on retry. |
| pause_writer authority insert, workflow lock and pool update | Keep the tagged authority insert and matching pool update. Replace the workflow application-lock test with a tagged head or fact write for the first accepted start. | Confirm the blocking session, both returned identities and fingerprints, exactly one terminal fact and output per accepted stream and revision stability for reads. |
| Initialization, infrastructure, worker eligibility, subscription and governance probes | Hold or alter the exact work item, head, checkpoint, typed worker fields or registered member. Replace the recovery-document constraint probe with the corresponding trusted typed checks. Keep separately damaged governance payloads isolated. | Compare raw keyed rows and independently reopened provider views. Missing or disabled constraints, incompatible journals and metadata drift fail closed. No successful observation may rewrite an unrelated row. |
| DAG inventory, disposal and repair | Include every named physical table and relevant sequence position in consistent inventory and verification. Read typed duties by run, recipient and timer identity. | Verify operation replay and terminal projection against an independently retained backup. A damaged observer or child obligation prevents unsafe pruning or repair. |

## Ordinary distributed admission

Append with an ordinary dispatch extends the existing reservation sequence with one exact ordinary budget before affected aggregate keys. Read the budget under exclusion before locking the distinct authority witnesses in stable order. Authority-only physical observations, fences and returns never acquire a budget. The budget table is separate from protected governance. Its primary key locates one partition and name. Unbound appends omit this work. See the [transaction contract](../../add-shared-execution-resource-limits/artifacts/stage-24-transaction.md).

On SQL Server, acquire the ordinary application lock before discovering affected owner IDs. Batch their authority reads in the reserved order. A timeout on that ordinary lock during the initial reservation can return a conflict after rollback. The rule does not cover command timeouts, later failures or ambiguous commits. See [Stage 2.7](../../add-shared-execution-resource-limits/artifacts/stage-27-live.md).

An ordinary denial writes one derived wait row after taking the budget and authority locks. The ordered (resource, class, sequence) index serves one head per configured class. The instance and due indexes serve recovery. Physical return and withdrawal update class heads after authority without reversing into a budget lock. A wake grants no execution right. See the [durable wait contract](../../add-shared-execution-resource-limits/artifacts/stage-25-parking.md).
