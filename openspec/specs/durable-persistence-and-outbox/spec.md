## Purpose

Define the persistence, outbox, serialization, and retention capabilities required by OrcaCore durable execution.

Include atomic ordinary dispatch admission and recoverable wait state.

## Requirements

### Requirement: Workflow store persists first-class durable records
The durable system SHALL persist workflow instances, checkpoints, waits, timers, route-level and
per-instance inbox records, consumed-event identity, fanout target snapshots, pending start intents,
internal continuations, external outbox records, poison/dead-letter state, history, and operational
projections through explicit provider boundaries.

#### Scenario: Contract checks across all cases
- **WHEN** certifying a provider transaction or recovery path against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

One accepted route or workflow transition SHALL
commit its complete related record set atomically; no host-local dictionary or residency state may
be the authority after acknowledgement or restart.

The system SHALL persist distinct typed dag-run-v1 streams, immutable graph/input/bindings, node input/output presence and bytes, failures/blocking, cancellation and terminal facts. WorkflowStreamId SHALL preserve workflow signatures/rendering and add DurableAggregateKind (Workflow=0, DagRun=1), AggregateKind, Guid? DagRunId and ForDagRun(Guid); empty/cross-kind collisions and workflow-only use of DAG streams SHALL fail closed. ProviderCommitBatch SHALL add DagRunAppendV1? DagRun, require it for DAG streams, reject workflow-only writes there and use the real IWorkflowEventStore.AppendAsync(ProviderCommitBatch). The 21 WorkflowEventCodec entries and orcacore-json-v1 bytes SHALL stay unchanged; separate DAG version-1 record/checkpoint framing SHALL reject unknown, extra, missing or inconsistent fields. Exact typed lease/load/discovery/subscription operations SHALL serialize run ownership; append SHALL compare current live owner/token/expiry and expected version, then atomically commit records, operation receipt, checkpoint, node/index and subscriber/outbox writes or none. Exact operation replay SHALL reuse its receipt; divergent reuse SHALL fail. DAG caller start keys SHALL bind atomically in a separate DAG namespace; child starts SHALL NOT use caller keys. Present-null SHALL commit presence and four UTF-8 bytes null. Separate child-stream commits SHALL reconcile deterministically, never claim cross-stream atomicity.

Run ownership SHALL use provider-persisted FIFO acquisition requests with stable request/owner/purpose/sequence, 30-second waiting expiry and retained consumed receipts. Bridge-only BeginTurn/RenewTurn/EndTurn/AbandonTurnRequest SHALL expose fences without a Dag.Hosting provider-port bypass. A grant SHALL have at most a 5-second lease and an absolute 15-second deadline that renewal cannot extend; one mutation turn SHALL release before idle/child/capacity waits. Compact non-created events SHALL contain only changed-node facts/value writes, with one overwritten full current checkpoint; immutable graph/input SHALL be persisted at creation, never copied into every event.

#### Scenario: Durable state is committed
- **WHEN** a workflow transition creates state, wait/timer ownership, a continuation, and an outbound event
- **THEN** the provider commits the instance/checkpoint and every related ownership/outbox record as one atomic batch or commits none

#### Scenario: Definition fanout is accepted
- **WHEN** ingress accepts a definition-scoped fanout route
- **THEN** the provider atomically persists the complete current nonterminal target snapshot plus independently deduplicated target inbox ownership or rejects before partial ownership

#### Scenario: Start-or-deliver is accepted before a definition host exists
- **WHEN** callback-only ingress accepts an exact-definition route
- **THEN** the provider persists the input-bound pending start intent, event, and handoff without requiring a local definition or inferring workflow input from event payload

#### Scenario: DAG append rejects an expired turn
- **WHEN** a provider write arrives after its short turn's absolute deadline
- **THEN** the provider rejects its old fence without input/start/checkpoint/outbox effects

#### Scenario: Compact DAG tail replays with the current checkpoint
- **WHEN** a run transitions one node after creation
- **THEN** the event stores only changed-node facts while checkpoint-plus-tail reconstructs the same bound graph/input/node state

### Requirement: Outbox delivery is adapter-driven and at-least-once
Outbound durable application events SHALL flow through the external outbox pump and the
application-shaped `IWorkflowEventDispatcher`, never through a provider record callback or broker
SDK owned by OrcaCore.

#### Scenario: Contract checks across all cases
- **WHEN** certifying a provider transaction or recovery path against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The dispatcher SHALL receive only `WorkflowOutboundEvent` and return the
closed `Succeeded`, `RetryableFailure`, or `PermanentFailure` result. Success marks the record
dispatched. A retryable failure or adapter exception retains retryability only below the durable
external publication failure limit under DU-083. Cancellation releases the claim and
permanent failure commits observable poison. Ambiguous send recovery SHALL reuse the same outbound
`EventId`. Internal continuation records SHALL use their own runtime pump and SHALL never reach the
application dispatcher.

The runtime SHALL partition one logical outbox into continue-only, workflow-event-only, the three DAG child kinds dag-child-start-v1/dag-child-join-v1/dag-child-cancel-v1, DAG-role-only dag-run-ready-v1, and remaining internal dispatch. Every durable host SHALL install the dedicated three-child-kind pump regardless of dispatcher/DAG role. A role-free host SHALL NOT claim ready records. IMessageDispatcher remains the internal dispatch port, not a compatibility transport or DAG runtime pump; its selector SHALL exclude all six reserved kinds. IWorkflowEventDispatcher SHALL receive only workflow-event. Wrong-lane records SHALL release/reject before callback or acknowledgement, never silently become Dispatched. Trusted owner coordinates SHALL survive malformed payloads; poison/retry SHALL preserve uncertain admission. Ready hints SHALL use existing outbox records with null progression recipient or exact boot-host observer recipient/subscription. Subscribe-and-version-recheck plus atomic append notifications SHALL close lost-wake races; delivery acknowledgement SHALL NOT release admission.

Addressed observer hints SHALL have an exact trusted subscription coordinate. Expired/unsubscribed dead boot-host observers SHALL be pruned within the bounded maintenance interval or after an active claim expires, without removing unaddressed progression, child, poison or uncertain admission records. Observer maintenance SHALL NOT count as business pending-message pressure. Unaddressed ready work SHALL remain recoverable on any capable DAG host.

The three child kinds and unaddressed ready hints SHALL count as internal DAG pressure; addressed observers SHALL have separate operational counters/gauges and SHALL NOT count as external/business backlog. Exact WorkflowOperationalPressure additions and gauge names SHALL use existing operational snapshot/stuck-refresh APIs without adding application enumeration. DAG stream/checkpoint/stuck projections SHALL derive from committed heads and preserve existing workflow semantics.

Unaddressed dag-run-ready-v1 hints SHALL acknowledge bounded validated/coalesced scheduler wake acceptance, not mapper completion or child admission. No ready claim SHALL span mapper evaluation. DAG-role hosts SHALL continuously page authoritative nonterminal-run discovery, wrapping after every full pass with at most five seconds between passes, so acknowledged/lost/poisoned hints and death during evaluation do not erase Ready work. Addressed observer/child acknowledgements SHALL keep their distinct hub/committed-transition rules. DG-P24 SHALL certify these boundaries on real PostgreSQL and SQL Server.

#### Scenario: Local commit succeeds before external delivery
- **WHEN** workflow progression and one outbound application event commit before the broker send
- **THEN** dispatcher retry proceeds independently with the same complete event identity and cannot roll back the committed workflow transition

#### Scenario: Host fails after broker send
- **WHEN** external dispatch succeeds but the host fails before committing its acknowledgement
- **THEN** the next claim may resend the same `EventId` and the system makes no exactly-once transport claim

#### Scenario: Internal continuation is claimed
- **WHEN** the continuation pump claims runtime-owned work
- **THEN** no `IWorkflowEventDispatcher` invocation or external broker mapping occurs

#### Scenario: Wrong runtime lane cannot acknowledge a DAG record
- **WHEN** an application or IMessageDispatcher pump receives a DAG record
- **THEN** it releases/rejects the claim without invoking the transport or marking Dispatched

#### Scenario: Durable host has no DAG role
- **WHEN** the every-host child pump has a terminal child to join
- **THEN** it progresses the join but never claims a dag-run-ready-v1 record

#### Scenario: Dead observer notice is purged without losing progression
- **WHEN** a boot host dies and its subscription and any claim lease expire
- **THEN** bounded maintenance removes only its addressed notices and preserves every unaddressed/child/poison admission record

### Requirement: Durable payloads cross boundaries through explicit serializers
Every persisted workflow input, state, output, accepted-event payload, pending start input, and
outbound-event payload SHALL use the single fixed `orcacore-json-v1` workflow value codec with
declared-type graph validation before commit.

#### Scenario: Contract checks across all cases
- **WHEN** certifying a provider transaction or recovery path against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Event contract descriptors SHALL bind payload type and
schema identity explicitly. Provider-native JSON, configurable serializer/converter hooks, CLR or
assembly type names, and application-selected content types SHALL NOT define persisted workflow
value identity. Provider record framing MAY use provider-owned protocol serialization but SHALL NOT
alter or reinterpret fixed-codec value bytes.

#### Scenario: Persisted payload is read after restart
- **WHEN** a replacement host rehydrates workflow state, a pending event, start intent, or outbound record
- **THEN** fixed-codec validation/materialization reproduces the declared value without provider-specific or application-replaceable serialization

#### Scenario: Unsupported value graph reaches ingress or publish
- **WHEN** a declared/runtime graph contains unsupported polymorphism, converter policy, cyclic shape, or unapproved collection representation
- **THEN** validation fails before event ownership, start intent, workflow progression, or outbox commit

### Requirement: Retention and purge preserve runtime correctness
Provider-owned retention, archival, and physical cleanup SHALL be distinct from active-memory
eviction and SHALL never remove active instances, pending or claimed inbox events, fanout target
ownership, unresolved start intents, internal continuations, retryable/claimed external outbox
records, lease obligations, confirmation tombstones, poison evidence required by policy, or audit
state needed for supported inspection.

#### Scenario: Contract checks across all cases
- **WHEN** certifying a provider transaction or recovery path against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Public application `Archive` and `Purge` members SHALL remain
deferred and absent. Cleanup SHALL be reachable through a documented host/provider maintenance
owner and certified against live references; a test-only provider helper is insufficient.
Archive timestamps SHALL be provider-owned metadata: an aggregate projection upsert SHALL preserve
an existing archive timestamp, and an event stream without an instance projection SHALL NOT be
reported as successfully archived.

#### Scenario: Old operational artifacts are purged
- **WHEN** provider maintenance evaluates an artifact that has passed the configured retention boundary
- **THEN** it removes the artifact only after proving no live runtime, inbox, outbox, lease, start-intent, poison, or inspection reference requires it

#### Scenario: Application package is inspected
- **WHEN** public API and packed-consumer baselines are checked
- **THEN** no `Archive`, `Purge`, retention-policy, or provider-cleanup member appears on ordinary workflow definitions, references, handles, or snapshots

### Requirement: First-release provider ownership and schemas are exact
The first release SHALL ship exactly the InMemory development provider, the PostgreSQL production target and the experimental SQL Server provider named by the package manifest.

#### Scenario: Contract checks across all cases
- **WHEN** certifying a provider transaction or recovery path against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Provisional RabbitMQ, Redis, shared Relational,
and ZeroMQ provider projects, inactive tests, SDK dependencies, packages, and orphan source roots
SHALL be absent. Broker-specific mapping SHALL remain application/companion-owned through
`IWorkflowEventDispatcher`. PostgreSQL and SQL Server SHALL each implement the complete current split
provider ports, including operational and maintenance ownership, without depending on one another or
reviving the deleted provisional SQL Server shape. Each shipped relational provider's first-create schema
SHALL contain its complete current table/index/sequence shape, its migration journal SHALL bind an
applied id to a canonical content digest, and its migrations SHALL contain no compatibility
`ALTER TABLE` upgrade DDL or renamed equivalent.

InMemory, PostgreSQL and SQL Server SHALL implement identical typed DAG stream/record/checkpoint, fenced lease/version append, discovery, caller-key binding, node/admission index and subscriptions. Production FIRST-CREATE scripts SHALL include complete dag_runs, dag_run_events, dag_run_operations, dag_run_nodes and dag_run_subscriptions tables, shared-outbox DAG owner/recipient columns, exact ordinal keys, state/version/fence constraints and discovery/claim/subscription indexes. No compatibility ALTER/upgrade or DAG-private transport SHALL be introduced. One transaction SHALL serialize ownership checks and all related records/notifications. Real-storage certification SHALL cover restart, competing owners/limits, append crash points, disjoint selectors, eager decode/null, separate-stream child reconciliation, cancellation/failure closure and notification races; in-memory success SHALL NOT establish durable support.

The complete first-create schema SHALL additionally contain dag_run_lease_requests with stable FIFO sequence, exact boot-owner/request/purpose, live-waiter expiry, absolute grant deadline, consumed receipt retention and one live request per owner/run. All providers SHALL enforce no same-owner bypass and no renewal beyond the absolute deadline. Real-storage DG-P14/DG-P15 SHALL prove remote child joins/cancellation progress behind a continuously renewing owner, with cancellation triggered by another DAG-role host and child cancellation consumed on a role-free host; DG-P16/DG-P17/DG-P18 SHALL prove release-before-idle, orphan-observer cleanup and compact-event/checkpoint parity.

The runtime SHALL evaluate mapping outside turn ownership, retain prepared immutable results and use short fenced recheck-and-append only. Provider transaction time SHALL use the explicit production DB-clock/internal certification-clock seam. Same-host requests SHALL use local arrival FIFO, with OwnerBusy for a second distinct live provider request. Real-storage DG-P19–24 SHALL certify slow valid mapper admission, distinct isolated run evaluation bounds, zero look-ahead and authored-order admission, exact pressure, local/provider arbitration, cross-run slow/stuck isolation and acknowledged/lost/poisoned ready-hint recovery. MaxConcurrentNodes SHALL NOT become a host-global mapper bound.

SQL Server SHALL continue to implement and certify the full durable role on real storage. Its ordinary workflow writes SHALL use keyed records with indexed stream histories and work discovery. Governance and resource-pool documents remain separate from workflow records and retain their own serialization and history costs. DAG streams use separate relational tables and participate in the same aggregate identity and notification decisions. SQL Server has no qualified operating envelope. Promotion SHALL require a separately reviewed storage change and qualification of independent-stream contention, recovery I/O as history grows, and tail latency under a declared workload.

#### Scenario: An application selects a v1 durable store
- **WHEN** an application needs durable execution covered by the v1 production storage target
- **THEN** the package guidance identifies PostgreSQL and discloses the experimental tier, coordinated storage cutover and remaining governance and resource-pool document limits of SQL Server

#### Scenario: Repository provider set is inspected
- **WHEN** project, package, source-root, SDK-version, migration, and future-registry guards run
- **THEN** only the three approved v1 providers remain, PostgreSQL and SQL Server initialize complete provider-native schemas from their first migrations, and every removed provider family has an explicit recoverable disposition

#### Scenario: FIFO fairness survives a continuously renewing owner
- **WHEN** host A keeps renewing and host B has an earlier waiting join or cancellation request
- **THEN** the 15-second hard deadline and stable FIFO order give B the next eligible turn on PostgreSQL and SQL Server

#### Scenario: Consumed waiter cannot retake its old position
- **WHEN** a released request ID is retried after another host obtains a turn
- **THEN** the provider returns StaleFence without resurrecting the old sequence or lease

### Requirement: Operational projections expose durable messaging pressure
Provider/host operator projections SHALL expose pending, retryable, claimed, permanent-failure, and
poison counts separately for internal continuations and external application events, together with
stream growth, checkpoint count/lag, and active-instance pressure required by the canonical
management and observability contracts.

#### Scenario: Contract checks across all cases
- **WHEN** certifying a provider transaction or recovery path against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Corresponding BCL observable gauges SHALL derive from the
same authoritative projections within the documented scrape interval without adding public
application enumeration or `Statistics()` APIs. Durable aggregate projection writes SHALL record
runtime-owned last activity from committed progress. A host/operator sweep SHALL explicitly refresh
stuck-state using a runtime-owned observation time and positive inactivity threshold before reading
a side-effect-free statistics snapshot; providers SHALL mark stale pending, running, or
cancellation-requested instances as stuck without classifying an ordinary external wait solely by
age. Durable projections SHALL persist only stuck fields produced by the durable runtime and SHALL
NOT retain unowned step-level stuck fields. Each shipped relational provider's periodic pressure
collection SHALL derive event growth and checkpoint lag from a transactionally maintained
stream-head/checkpoint join that includes stream-only artifacts, and SHALL NOT aggregate the
append-only event relation on every host sweep.

#### Scenario: Operator compares projection and telemetry
- **WHEN** a fixture creates pending continuation, external dispatch retry, poison, stream, and checkpoint states
- **THEN** the grouped operator projection and matching `orca.*` gauges report the same classified values within one scrape interval

#### Scenario: Durable instance stops making committed progress
- **WHEN** a pending, running, or cancellation-requested durable instance exceeds the validated host/operator inactivity threshold
- **THEN** provider-authoritative statistics and `orca.instances.stuck` include it using engine-authored last activity rather than a fixture-seeded flag

#### Scenario: Statistics are read without refreshing provider state
- **WHEN** a caller reads an operator-statistics snapshot without invoking the explicit stuck-state refresh operation
- **THEN** the provider returns the current immutable snapshot without writing durable state

#### Scenario: Stream exists without an aggregate projection
- **WHEN** an accepted durable stream has committed events but no current aggregate projection or checkpoint
- **THEN** provider pressure includes its stream growth and checkpoint lag through the maintained stream head

### Requirement: Provider implementations certify messaging ownership parity
The in-memory development provider and both shipped relational providers SHALL implement
the same logical route inbox, target inbox, fanout snapshot, pending start-intent, continuation,
external outbox, poison, and retention ownership contracts. Certification of each shipped relational provider
SHALL exercise restart and competing-host boundaries against real storage; in-memory-only success
SHALL NOT establish durable support.

#### Scenario: Provider host is replaced after acceptance
- **WHEN** one host accepts an event or commits an outbound record and another host claims the resulting work
- **THEN** the replacement observes the same envelope, route/target ownership, identity fingerprint, retry state, and payload bytes and completes at most one durable transition

#### Scenario: Provider cannot atomically own a fanout snapshot
- **WHEN** the complete target set exceeds the provider's approved atomic acceptance limit
- **THEN** ingress returns `Rejected(FanoutLimitExceeded)` before committing the envelope or any target ownership

### Requirement: Position-only workflow commits have an explicit protocol fact
`OrcaCore.Runtime.Protocol` SHALL declare `public sealed record WorkflowExecutionPositionChangedEvent : WorkflowEvent;` in namespace `OrcaCore.Abstractions.Durable`.

#### Scenario: Contract checks across all cases
- **WHEN** certifying a provider transaction or recovery path against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The record SHALL add no payload members beyond its inherited workflow-event identity, instance, command, causation, occurrence-time and optional `ParentInstanceId`/`RootInstanceId` lineage members. `WorkflowEventCodec` SHALL serialize and deserialize it using discriminator `WorkflowExecutionPositionChangedEvent` and the fixed `orcacore-json-v1` representation. This SHALL be the separately admitted twenty-second workflow codec entry. The previously admitted 21 workflow mappings and their bytes SHALL remain unchanged, as SHALL separate DAG record/checkpoint framing.

Providers SHALL atomically append this fact and its checkpoint using the existing expected-version batch. The fact is a concurrency fence, not a replacement envelope or permission to reconstruct a new position from the previous checkpoint. Matched writer/reader protocol and provider binaries are required; unknown discriminators SHALL fail explicitly. No mixed-version rolling upgrade or persisted-development-data migration is promised by this admission.

#### Scenario: A position fact survives provider replacement
- **WHEN** one provider instance commits a position fact and checkpoint and another instance reads the same durable store
- **THEN** the fact retains all inherited fields, the checkpoint and lineage match the committed position, and a stale expected-version append is rejected

#### Scenario: Existing workflow and DAG records are read
- **WHEN** records using the prior workflow mappings or separate DAG framing are decoded by the current binaries
- **THEN** their existing identities and representations are unchanged by the additive workflow position fact

### Requirement: Addressed DAG observers retain their first usable wake
Each provider SHALL maintain at most one live provider-generated addressed ready notice per run, boot recipient and subscription.

#### Scenario: Contract checks across all cases
- **WHEN** certifying a provider transaction or recovery path against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

A successful registration or renewal at the committed head SHALL store its AfterVersion cursor and lease atomically with the version check. A behind-head request SHALL return AlreadyChanged with the current head and preserve the stored cursor and expiry. An ahead-of-head cursor or conflicting owner SHALL be rejected.

An append crossing a live subscription cursor SHALL atomically preserve its first Pending, Retryable or Claimed generated notice whose version is strictly greater than that cursor. Preservation SHALL retain the ID, payload, state, dispatch attempt and lease. If the live notice version is at or behind the cursor, the append SHALL reuse its ID, replace its version and payload with the committed version, reset it to Pending, clear its lease and preserve its last attempt. The old claim SHALL fail acknowledgement, release and poison both before and after reclaim. In the absence of a live notice the append SHALL create a fresh Pending notice and preserve dispatched and poisoned history.

Only provider-generated addressed notices qualify. Explicit writes, unaddressed progression and child work SHALL retain their independent delivery semantics. Replaying a committed operation SHALL produce no further wake. A collision with a generated candidate ID SHALL fail the entire append even when the notice would be retained. Expired or unsubscribed registrations SHALL generate no new notice. Delivery SHALL wake only the addressed observer for an authoritative read of the latest checkpoint.

#### Scenario: Cursor renewal wins before a concurrent append
- **WHEN** a claimed notice at version 2 exists, the subscription advances its cursor to head 3, and an overlapping append commits version 4
- **THEN** the version 4 notice replaces the obsolete claim under the same ID and only a new attempt can settle it

#### Scenario: Append wins before a concurrent cursor renewal
- **WHEN** a version 2 notice is claimed for cursor 1 at head 3 and an overlapping append reaches version 4 before renewal at version 3
- **THEN** the renewal returns AlreadyChanged(4), the original cursor and lease remain in force, the claim succeeds and the observer can read version 4

#### Scenario: Delivery and append serialize
- **WHEN** a useful claimed notice and a later append overlap
- **THEN** settlement first leaves historical evidence and causes a fresh notice, while append first preserves the useful claim for settlement

#### Scenario: Caller writes share a recipient
- **WHEN** an append includes an explicit addressed write for the same registration as a generated notice
- **THEN** the explicit write has its own delivery and identity, and a collision with the generated identity rolls back the append

### Requirement: DAG observer admission is bounded per run

Providers SHALL serialize subscription admission, renewal and expiry against the effective clock
and committed version of one run.

#### Scenario: Contract checks across all cases
- **WHEN** certifying a provider transaction or recovery path against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

A provider SHALL grant at most 64 live subscriptions per run
across host boots. A live registration with matching coordinates SHALL renew at capacity. An
expired identity SHALL compete for a new slot. A new registration at the committed head and
at capacity SHALL return CapacityExceeded without changing any existing registration or notice.
A behind-head request SHALL keep returning AlreadyChanged before capacity is evaluated.

Ordinary relational mutations SHALL exclude expired registrations from notification work and the
associated observer reads. An operation that needs to verify a specific subscription identity
MAY load that exact registration. Expiry maintenance SHALL visit a bounded page at a time,
progress past blocked candidates across successive passes, and verify expiry and ownership
transactionally before removal. Retained poison evidence and active claims SHALL keep their
existing protection. Expired registrations SHALL consume no live slots.

#### Scenario: Two recipients contend for the final slot
- **WHEN** two independent stores try to add distinct subscriptions at the same head with 63 live registrations
- **THEN** one succeeds, one reports CapacityExceeded, and an existing registration can renew without increasing the count

#### Scenario: An expired registration has retained poison
- **WHEN** a subscription expires while its protected poison record remains and another expired registration is eligible for cleanup
- **THEN** the expired rows consume no slots, ordinary append ignores them, and bounded maintenance reaches the eligible row while retaining the protected evidence

#### Scenario: A behind-head subscriber arrives at capacity
- **WHEN** a request at the limit has a cursor behind the committed run head
- **THEN** AlreadyChanged carries the authoritative head and no new subscription or notice is added

### Requirement: DAG cancellation separates new appends from replay

The provider SHALL accept a fresh cancellation barrier only from Running under the normal version, purpose, fence, closure and payload rules. Identical receipts SHALL retain their original result. Existing V1 histories SHALL remain readable.

#### Scenario: An operation returns after a turn change
- **WHEN** a previously committed operation is retried with the same identity and fingerprint
- **THEN** the provider returns its original version without another append or outbox write, and conflicting content under that identity remains an integrity conflict

#### Scenario: A new command observes an existing barrier
- **WHEN** the host observes CancellationRequested before or during a turn
- **THEN** it returns AlreadyRequested without advancing the stream, and a terminal run continues to return AlreadyTerminal

#### Scenario: A fenced caller supplies an empty second barrier
- **WHEN** an otherwise valid new cancellation append targets a cancelling or integrity-faulted run even with no changed nodes
- **THEN** the provider rejects the operation as DAG_PROTOCOL_INVALID without changing the journal, checkpoint or outbox

#### Scenario: Historical records contain a redundant barrier
- **WHEN** a previously valid V1 history with a redundant empty barrier is read or replayed
- **THEN** the history keeps its stored versions and remains readable without migration

### Requirement: A provider grants exclusive execution authority
Exactly one authority record SHALL exist per store incarnation and workflow stream InstanceId. Creation SHALL bind the governance partition immutably. Host configuration SHALL NOT split the authority key. Each acquisition or takeover SHALL issue a strictly increasing epoch bound to a unique worker boot identity. A grant SHALL have a renewable expiry and revision. Only a fresh store incarnation isolated from prior writers SHALL resume a restored copy.

#### Scenario: Renewal and expiry
- **WHEN** a host renews, releases or attempts to reuse a grant
- **THEN** renewal and release SHALL compare the exact live grant, revision and current provider time under serialization. A grant SHALL be invalid at expiry
- **AND** stale operations SHALL never resurrect authority, including after cold eviction, ContinueAsNew, compaction, same-host restart or restore.

#### Scenario: Provider startup and store selection
- **WHEN** a store accepts workflow execution
- **THEN** PostgreSQL and experimental SQL Server SHALL use native first-create schemas, journal digest checks, authoritative time under exclusion, expiry discovery and conditional transactions
- **AND** InMemory SHALL enforce equivalent ordering within one shared development store
- **AND** a writer incapable of the protocol SHALL be excluded before accepting work. No role SHALL silently fall back to a version-only write.

#### Scenario: Host configuration disagrees
- **WHEN** two hosts address the same stream with different governance partitions
- **THEN** only the bound partition SHALL be eligible and the incompatible host SHALL fail before grant or dispatch without creating a second key

#### Scenario: Reacquisition without a stream change
- **WHEN** A pauses, B takes epoch 42 after 41 expires and A resumes with the same expected workflow version
- **THEN** A's renewal, release, dispatch authorization and mutation SHALL all fail even if B has not changed the workflow
- **AND** the next grant after B releases SHALL have a greater epoch even when A reacquires

#### Scenario: The old worker loses its renewal response
- **WHEN** a worker cannot prove its current ownership
- **THEN** it SHALL stop new dispatch, signal affected local work, retain physical accounting and reconcile before acting again
- **AND** a worker unable to process control requests SHALL NOT indefinitely renew through a separate healthy heartbeat

### Requirement: Conditional writes serialize with takeover and control
Every owner-authorized decision SHALL compare the live grant, control revision and pending intents, expected position and version, relevant absolute deadlines and exact operation, dispatch or obligation predicates in the same serialization domain as the write. The provider SHALL order grant changes, control registration, these checks and the resulting records atomically.

#### Scenario: Concurrent writers
- **WHEN** a provider attempts any write, including a grant, claim or control change, even if rejected at expiry
- **THEN** stale owners SHALL NOT write checkpoints, workflow events, inbox matches, successor records, governance effects or notices
- **AND** external admission and exact control intent registration MAY occur independently but SHALL NOT advance the interpreter
- **AND** grant bookkeeping SHALL NOT advance the workflow version.
- **AND** All writers SHALL acquire shared route and binding keys, sorted instance authorities, workflow records, governance and claim records in that order where applicable
- **AND** changed dependencies SHALL cause a fresh ordered attempt
- **AND** an observed expiry rejection SHALL persist a nondecreasing provider time floor or irrevocable retirement before acknowledgement.

#### Scenario: Rollback of clock after a rejected renewal
- **WHEN** provider time moves backwards after a worker received an expired-grant rejection
- **THEN** no operation SHALL reuse that grant even without an intervening takeover

#### Scenario: A transaction waits across takeover
- **WHEN** an old result is sent before takeover but its write acquires serialization after takeover
- **THEN** the provider SHALL reject the old authority even if a separate activity check succeeded earlier
- **AND** if the result instead commits first, the successor SHALL observe it and avoid redispatch

#### Scenario: A remote stop arrives before a result
- **WHEN** a stop intent is stored while the active body finishes
- **THEN** the owner SHALL re-evaluate that control before the next ordinary decision and the provider SHALL reject any stale result bypassing that intent

### Requirement: Claims have separate fenced dispositions
Every timer, continuation and application outbox claim SHALL have a unique attempt identity, expiry and an exact conditional disposition. A workflow owner SHALL NOT gain claim authority from its epoch. A claim SHALL NOT grant workflow advancement authority. Acknowledgement or release SHALL compare the current unexpired claim attempt and require its appropriate durable disposition.

#### Scenario: Recovery during a batch
- **WHEN** a claimant loses ownership, a batch is cancelled or one record fails
- **THEN** lost-owner discovery SHALL take over the outstanding duty without letting an old claim undo a new assignment
- **AND** batch cancellation or a failed record SHALL leave unrelated entries independent and every unfinished claim released if possible or durably recoverable.

#### Scenario: An advanced timer client holds only a TimerId
- **WHEN** the same process reclaims a timer and a legacy client attempts an unfenced claim, completion or release on the new store
- **THEN** the provider SHALL reject the operation explicitly before mutation and SHALL NOT infer current claim authority from the TimerId

#### Scenario: A delayed timer release reaches the provider
- **WHEN** a worker pauses after a client-side time check and a successor reclaims the timer before release
- **THEN** the old acknowledgement and release SHALL leave the replacement claim untouched

#### Scenario: A batch is interrupted
- **WHEN** the first acknowledgement fails or the host reaches its drain limit with unentered siblings
- **THEN** no unrelated failure SHALL cancel a running workflow and each unfinished record SHALL be accounted for by exact release or bounded recovery without losing a durable signal

### Requirement: Revoked dispatches can report physical return
The store SHALL bind each durable dispatch to its original supervisor, store incarnation, InstanceId, boot, epoch, generation, operation, attempt and unique dispatch ID. It SHALL accept an authenticated append-only return receipt from that supervisor against the original identity even after revocation or terminal publication.

#### Scenario: A late return races disposition
- **WHEN** the supervisor reports physical return
- **THEN** receipt recording SHALL serialize with disposition, reject substitutions, deduplicate identical submissions and retain a recoverable wake while a decision is pending
- **AND** it SHALL convey no workflow, grant, result, successor or resource authority.

#### Scenario: A revoked worker finishes rollback
- **WHEN** B takes over, A returns and A's receipt acknowledgement or notification is lost
- **THEN** B SHALL recover the exact receipt by rereading the store and a repeat submission SHALL have no additional effect
- **AND** an attempt to name a successor dispatch SHALL fail and a late receipt after terminal publication SHALL leave the outcome and all tickets unchanged

### Requirement: Durable catalogs protect every access path
Each Durable adapter SHALL implement DU-080 atomic compare-and-bind and exact read checks for the store incarnation. All direct and staged registrations, lazy first use, pending starts, DAG children, checkpoints, outputs, rollover and terminal reads SHALL preserve the original contract references. A backend with no binding capability SHALL fail closed before serving work. Stored input content identity SHALL remain distinct from schema identity.

#### Scenario: Competing first registrations
- **WHEN** overlapping batches concurrently declare incompatible bindings in an empty store
- **THEN** one compatible transaction wins, no losing-only row or handle escapes, and an identical retry can recover the committed result after a lost reply

#### Scenario: Reopening a completed workflow
- **WHEN** a second worker requests the state of a completed instance using a mismatched contract or a stale cache after store replacement
- **THEN** it reloads authoritative bindings and refuses an incompatible read before invoking any decoder

### Requirement: Eligible selection and independent dispatch
Durable adapters SHALL filter by role and exact binding before ranking, limiting and claiming executable or typed dispatch work. Inline, retry and recovery paths SHALL apply the same eligibility decision. Owner contention, a stale revision and missing local support SHALL preserve recoverability without charging handoff failure or a global delay. Real failures SHALL be isolated per record under DR-080.

#### Scenario: Incompatible burst precedes eligible work
- **WHEN** a batch limit of one encounters thousands of earlier incompatible items
- **THEN** a compatible record can progress without any unsupported claim and the unsupported items stay visible to their own worker

#### Scenario: A dispatcher cannot read an outbound type
- **WHEN** an old dispatcher lacks a valid stored concrete mapping
- **THEN** it does not poison or acknowledge the record, a matching dispatcher can send with the original EventId, and genuinely corrupt bytes remain diagnosable independently

#### Scenario: Busy owner holds a sibling branch
- **WHEN** another host retries a matching inbox handoff beyond the poison threshold while the owner remains live
- **THEN** contention consumes no failure attempts and the delivery remains eligible for one committed application

### Requirement: Inbox recovery preserves a single destination
A Durable redrive SHALL atomically close one eligible poisoned episode and schedule only its original unconsumed delivery. It SHALL revalidate immutable bytes, contract proof, recipient, active subscription or exact original wait, eligibility, capacity and owner authority. It SHALL preserve event and delivery IDs, order, cause, correlation and the frozen audience.

#### Scenario: Capturing the exclusive destination
- **WHEN** an exclusive handoff fails or the store poisons the exclusive delivery
- **THEN** the store SHALL capture the exact candidate instance, WaitId and revision under the owner fence
- **AND** it SHALL NOT infer a missing binding from a later lookup.

#### Scenario: Reserving the original destination
- **WHEN** a redrive succeeds
- **THEN** the store SHALL persist a new generation, pending reservation, destination restriction, wake, command receipt and audit in one transaction
- **AND** prior attempts, outcomes and deduplication SHALL survive.
- **AND** the consumer SHALL recheck the destination at consumption.

#### Scenario: New observers and a competing timeout
- **WHEN** an operator retries a failed delivery after membership changes and the bound exclusive wait times out before consumption
- **THEN** no new observer or later wait receives it and the expired destination cannot be resumed, even when no future wait occurs. The transition or a bounded durable sweep releases capacity once and opens a single closure-only episode

#### Scenario: A shared wait times out
- **WHEN** one wait on a still-live subscription expires during repair
- **THEN** its subscription delivery remains available for the next eligible occurrence

#### Scenario: Capacity and stale claims
- **WHEN** the target is full or an active claim, stale owner, ambiguous binding or missing proof prevents safe repair
- **THEN** the operation leaves the original episode open without any new pending work or partial reservation

#### Scenario: Recovery crashes
- **WHEN** a host dies immediately before or after a successful redrive commit
- **THEN** recovery sees either the original failure or exactly one discoverable new generation and rejects stale writes from older attempts

### Requirement: External publication recovery preserves dispatch identity
Only committed external workflow-event publications SHALL qualify for outbox redrive. The store SHALL preserve the original publication, payload, contract, destination proof and EventId, fence prior claim attempts and atomically make one new dispatch generation eligible. An uncertain send SHALL require verified downstream deduplication or reconciliation proving safe resend. Internal work SHALL remain outside event administration.

#### Scenario: Transport proof on reclaim
- **WHEN** a dispatcher considers a redriven publication
- **THEN** the dispatcher SHALL filter before claim by the pinned transport mapping
- **AND** on every reclaim and immediately before every resend verify the immutable destination and continuing safety evidence
- **AND** block changed destinations and expired evidence
- **AND** a negative lookup without fencing or quiescence of prior senders is insufficient.

#### Scenario: Lost acknowledgement
- **WHEN** an earlier send could have reached a sink with no proven duplicate protection or reconciliation
- **THEN** the operator cannot blindly resend it and can record a reconciled resolution without reporting a new send

#### Scenario: Dispatcher replacement after scheduling
- **WHEN** another host would dispatch through a changed destination or a prior sender may still act after deduplication coverage expires
- **THEN** no unsafe resend occurs and failure remains inspectable while mere absence of local support defers

#### Scenario: Stale failure write
- **WHEN** a previous generation attempts settlement after a redrive
- **THEN** the provider rejects the stale attempt without changing current eligibility, budget or outcome

#### Scenario: Producer completed
- **WHEN** a verified recoverable publication remains after its publishing workflow completes
- **THEN** dispatch can retry that publication under its original identity without reactivating the workflow or changing an internal continuation

### Requirement: Maintenance preserves unresolved evidence
Poison SHALL release its pending capacity once and retain evidence, identity and all referenced data needed for repair. Maintenance SHALL protect open episodes, pending redrives, active claims and shared references. Disposal after settlement SHALL require the existing retention and reference checks and preserve duplicate decisions, previous dispositions, command receipts and required audit history.

#### Scenario: Shared payload survives a sibling resolution
- **WHEN** an operator closes one failed recipient and another still needs its payload
- **THEN** cleanup cannot remove the shared data or erase prior consumption and duplicate detection

### Requirement: Protected disposition remains recoverable through separate commits

The fenced retry or exit decision SHALL preserve evidence distinguishing eligibility, proven non-entry, possible physical entry, physical return and uncertain external effect. Each owner SHALL revalidate the evidence under current provider fencing and expected workflow version. Every pending action SHALL retain an independent durable wake through disposition and publication. Commit the decision, original grant, scoped result or workflow election, evidence and recovery obligation together.

#### Scenario: Preserving the disposition across owners and provider versions

- **WHEN** a provider handles a protected operation
- **THEN** Store an immutable intent ID and purpose.
- **AND** Governance SHALL bind each receipt to that intent, purpose and complete original group under current authority and the existing lock order.
- **AND** Preserve distinct ordinary, compensation and confirmed-stop evidence.
- **AND** A private pending duty SHALL survive a final election and SHALL NOT permit business entry under an elected workflow stop.
- **AND** A new, incompatible provider protocol SHALL reject legacy writers before mutation.

#### Scenario: A worker adopts a pending obligation

- **WHEN** an eligible owner takes over
- **THEN** it SHALL match the original store incarnation, partition, workflow, generation, lexical occurrence, token, exact normalized request and, once granted, the full original ticket group and any operation, attempt and dispatch against the committed decision.

#### Scenario: Release succeeds and the acknowledgement disappears

- **WHEN** a worker dies after governance commits release but before workflow publication, possibly after transfer to a queued successor
- **THEN** the replacement SHALL reconcile the original intent against the matching receipt without rerunning business code, releasing the successor or requiring a zero pool count
- **AND** duplicate delivery SHALL preserve the same decision and at most one visible outcome.

#### Scenario: Evidence disagrees with the original grant

- **WHEN** a successful receipt cannot be verified against the original token, ownership, permitted confirmation and complete ticket identities, units and provider generations
- **THEN** the runtime SHALL preserve the pending outcome and original evidence, expose a diagnosable recovery duty and withhold progression
- **AND** it SHALL NOT invent quarantine, substitute a grant, reacquire missing tickets or repeatedly enter business code.

#### Scenario: An elected outcome needs repair

- **WHEN** an elected disposition has inconsistent evidence or reconciliation loses its owner
- **THEN** the provider SHALL permit narrowly fenced duty updates preserving the winner and the wake, independently of ordinary claims, even while final failure is pending
- **AND** it SHALL withhold dependent publication, use bounded backoff and retain a low-rate read-only check after the attempt budget, with privileged redacted diagnostics and an audit trail
- **AND** only an exact authoritative reconciliation can resume disposition. A safe retry of the same intent requires intact original ownership and no conflicting receipt. No operator assertion can manufacture release.

#### Scenario: Governance recovers after the write budget is exhausted

- **WHEN** close repeatedly times out before writing, the owner changes and the provider becomes available
- **THEN** a low-rate probe SHALL automatically schedule the current owner to finish against a matching receipt or, given intact ownership, authoritative absence of conflicting evidence and continuing permission, to retry the exact action with a bounded budget
- **AND** failed batches SHALL preserve low-rate spacing across restart. Contradictions SHALL remain blocked. No probe can supply trusted confirmation.

#### Scenario: Two detached tokens compete for a confirmation ID

- **WHEN** a trusted caller requests confirmation of a detached token and another caller uses the same ID for a different token
- **THEN** the detached obligation SHALL remain independent of any candidate ID. Only the atomic governance commit accepting the trusted request under MG-064 SHALL bind the winner, release its exact original group, persist the receipt and schedule reconciliation even for a terminal workflow
- **AND** an unaccepted or conflicting candidate SHALL confer no authority and cannot prevent a later eligible fresh request
- **AND** recovery following release before the workflow tombstone SHALL finish only the accepted winner under current authority without reopening the workflow or inventing confirmation.

#### Scenario: The same proof arrives twice or with changed coordinates

- **WHEN** a receipt or attestation is replayed
- **THEN** an identical verified record SHALL be idempotent, a changed binding SHALL be rejected and contradictory authoritative evidence SHALL block affected settlement
- **AND** no version conflict, cleanup retry or acknowledgement loss SHALL re-enter the business body.

#### Scenario: A stale worker reports return

- **WHEN** a fenced worker reports a physical return for its original dispatch
- **THEN** only that exact dispatch MAY gain return evidence
- **AND** the report SHALL confer no current grant, result authority or external stop proof.

#### Scenario: A writer cannot interpret protected evidence

- **WHEN** a worker lacks the required persisted protocol or the store has an incompatible incarnation
- **THEN** the worker SHALL be rejected before admission or mutation, preserving the durable duty for a compatible owner.

#### Scenario: A store is restored after cutover

- **WHEN** an operator restores an isolated compatible backup under a fresh incarnation
- **THEN** the provider SHALL reject old writer authority, preserve original evidence and unresolved capacity, and rediscover every pending action under new authority
- **AND** a release present in the reconciled restored history SHALL discharge its original duty once under current authority using the original coordinates
- **AND** an earlier backup without that release SHALL retain the original duty and reject late receipts from the old store even for the same intent. Any new action requires fresh authority and full revalidation there
- **AND** admission SHALL remain blocked until post-backup activity, effects and capacity are accounted for. No historical receipt SHALL be rewritten to impersonate new proof.

### Requirement: Committed DAG records determine the run projection
For a retained DAG run the provider SHALL be able to reconstruct execution state from the complete ordered typed run records through an independently retained, trusted head. It SHALL use the same versioned record validation and state reducer as append. Each append SHALL preserve the existing atomic checkpoint, index, operation receipt and outbox boundary. Ordinary progression SHALL retain the verified current checkpoint path.

#### Scenario: Replay is side effect free

- **WHEN** the provider replays a retained run
- **THEN** Replay SHALL reject incomplete, inconsistent or unsupported evidence and SHALL NOT invoke application code or emit effects.

#### Scenario: A retained run has a complete prefix through its head
- **WHEN** the verifier folds from the creation record through the pinned committed version
- **THEN** it SHALL reproduce the canonical snapshot bytes and all derived node fields including child identities, ordering, typed value presence and cancellation status
- **AND** it SHALL compare the result against the trusted digest and immutable run identity independently of the projection under inspection

#### Scenario: A projection is damaged or absent
- **WHEN** the original head and history are intact but checkpoint bytes or derived node rows differ
- **THEN** verification SHALL report a projection mismatch without changing live state
- **AND** a valid snapshot alone SHALL NOT certify incomplete history as replayable

#### Scenario: The history or head cannot be trusted
- **WHEN** creation, an intermediate record, the final suffix, an operation binding or trusted head evidence is missing, inconsistent or unsupported
- **THEN** the verifier SHALL report the run as unverifiable and SHALL refuse repair without shortening the stream, selecting a new head or inferring facts from node rows

#### Scenario: A child outcome is already committed
- **WHEN** replay encounters mapped inputs, committed child results, cancellation or a terminal record
- **THEN** it SHALL apply recorded facts without evaluating a mapper, entering a step, restarting a child or issuing any notification or acknowledgement

### Requirement: Offline DAG repair preserves execution authority and delivery obligations
An explicitly invoked provider maintenance operation SHALL rebuild only a verified checkpoint payload and derived node projections (SQL node rows or the InMemory snapshot node collection) for an isolated run under exclusive writer exclusion. It SHALL atomically compare the pinned head, identity, evidence and repair preconditions again before replacement.

#### Scenario: Repair preserves the original evidence

- **WHEN** an operator attempts to repair a run
- **THEN** The repair operation SHALL preserve the original digest, version, state, receipts, start bindings, leases, fences, queued turns, subscriptions, clocks, child streams, effect evidence and delivery records. Loss of required non-replayable evidence SHALL block repair.

#### Scenario: Provider maintenance is explicit

- **WHEN** an operator uses the maintenance interface
- **THEN** Relational maintenance SHALL be available outside a test runner. InMemory repair SHALL operate inside the same isolated live store under its gate, require an independent immutable image captured before damage and replace the node collection and checkpoint together. The operation SHALL be idempotent and SHALL NOT grant execution authority or repair automatically on a normal read.

#### Scenario: Repair is interrupted or repeated
- **WHEN** a verified rebuild fails before committing or a caller retries after an unknown commit result
- **THEN** observers SHALL see either the whole old projection or the whole verified replacement
- **AND** a repeat against an already matching projection SHALL be a no-op without advancing the head or appending work

#### Scenario: A writer or a competing identity invalidates the plan
- **WHEN** exclusion cannot be established, a live turn exists, a required coordinate changes or a rebuilt child identity collides with another run
- **THEN** the provider SHALL refuse the plan without partial updates and require a fresh verification before a later attempt

#### Scenario: A repaired run has pending work
- **WHEN** normal hosts restart after repair of a waiting, cancelling or already terminal run
- **THEN** existing fenced execution and delivery paths alone SHALL resume applicable duties
- **AND** a prior operation replay SHALL retain its exact receipt while a stale fence SHALL fail for a new append

#### Scenario: Evidence outside the projection is lost
- **WHEN** required ownership, receipt, child or pending-delivery evidence is missing or cannot be established
- **THEN** projection repair SHALL refuse to manufacture it and SHALL leave recovery to the existing integrity or store restoration procedure

### Requirement: Durable providers claim bounded groups of eligible continuations atomically
PostgreSQL, SQL Server and InMemory SHALL support the same internal grouped selection on an explicitly capable store for worker-scoped, continue-only requests. Each provider SHALL check incarnation, capability, binding, destination, kind, state, due time, expiry and live instance exclusion before ordering and limiting.

#### Scenario: Distinct streams receive priority

- **WHEN** a provider selects records for a grouped continuation claim
- **THEN** Under the same exclusion that publishes leases the provider SHALL allocate up to r distinct eligible keys first, then take extra records only for selected keys in successive fair rounds, never exceeding e extras, K records per key or the row limit.

#### Scenario: Independent record leases survive grouping

- **WHEN** the provider claims or settles grouped records
- **THEN** A selected record SHALL retain its own identity, attempt, provider-time lease and conditional disposition. Partial settlement SHALL NOT make a still-leased key available to another continuation worker within the supported compatibility boundary. Grouping SHALL NOT delete, merge, rewrite or fabricate recovery signals or confer execution authority.

#### Scenario: Eligible peers precede duplicates
- **WHEN** A has five eligible records, B and C have one each, r is two, e is two, K is three, the read allows four and A and B are first in turn order
- **THEN** the store SHALL give A and B one record each before adding two more for A
- **AND** C SHALL retain its place relative to newly enqueued or retried records

#### Scenario: An ineligible prefix cannot hide a peer
- **WHEN** incompatible, live-leased, deferred, missing-binding or temporarily locked records precede continuously eligible work
- **THEN** the provider SHALL preserve capability filtering, independent binding repair and eventual progress of the eligible peer under continued service
- **AND** it SHALL NOT spend business retry budget on unsupported work or treat missing identity as a shared grouping key

#### Scenario: Two callers and a partially settled lease
- **WHEN** grouped and ordinary continuation workers race for one key, then one member is released while another lease remains live
- **THEN** the competing worker SHALL NOT acquire that key until no such lease remains live
- **AND** expiry SHALL allow conditional reclaim with a fresh attempt and stale marks, poison or releases SHALL have no effect on the newer claim

### Requirement: Grouped continuation selection is explicitly negotiated and isolated
Only the actual store receiving an explicitly bounded worker continuation request SHALL enable grouped selection. An unavailable capability SHALL use the existing ordinary claim path with no widened request, reserving one worker per possible row during preparation only. Before dispatch it SHALL conditionally release duplicate attempts for the same key, return unused worker permits and retain exactly one permit per admitted head.

#### Scenario: Ordinary claims and failed grouped calls

- **WHEN** the provider handles a continuation claim
- **THEN** A failed or ambiguous grouped operation SHALL NOT be reissued as an ordinary claim in the same turn. Existing ordinary requests and selectors, outbox partitions, public provider methods, persisted identities, clocks and lease formats SHALL remain compatible.

#### Scenario: Stream identity determines eligibility

- **WHEN** a worker evaluates continuation candidates
- **THEN** Use the persisted workflow stream instance as the exclusion key. Group only rows with matching non-null worker targets. Mismatched targets SHALL fail closed before ranking. Eligible untagged legacy rows SHALL receive fair singleton service with trusted stream validation and the same live-stream exclusion, never supplemental selection. Missing version proofs SHALL require repair or verified migration.

#### Scenario: Reader and writer compatibility

- **WHEN** workers of different revisions could access one store
- **THEN** Mixed and rollback deployments SHALL satisfy PR-080 and prove compatible readers, writers and claim exclusion for all outstanding and newly written rows. Where a prior worker cannot exclude untagged same-stream claims, operators SHALL drain and fence it or verify a migration and compatible writes before overlap.

#### Scenario: An older store or decorator handles a request
- **WHEN** the installed store does not explicitly support the grouped bounds
- **THEN** the pump SHALL request no more rows than it reserved workers and retain per-attempt settlement and bounded refill
- **AND** the pump SHALL NOT bypass the store, widen the public request speculatively or disable periodic discovery

#### Scenario: Two fallback records name the same blocked workflow
- **WHEN** a decorator returns two records for A with two workers available and A blocks
- **THEN** the pump SHALL retain only one attempt for A, return the other permit before dispatch and offer the free slot to B or due recovery while A remains blocked

#### Scenario: Legacy and corrupt targets share a stream with current work
- **WHEN** a tagged A, an untagged A and an A row targeting B compete in either claim order
- **THEN** upgraded workers SHALL exclude A while any A lease remains live, reject the target mismatch without executing B and never group the untagged row
- **AND** a rollout with an older worker unable to honor that exclusion SHALL fail compatibility qualification

#### Scenario: Another outbox consumer is active
- **WHEN** a workflow event, lifecycle, DAG or unscoped claim runs alongside a grouped worker
- **THEN** its existing selector and delivery semantics SHALL remain unchanged and no non-continuation row SHALL enter the grouped path

### Requirement: Hosted work claims carry lane-specific limits through every provider
The Durable host SHALL pass the relevant batch ceiling and lease on each new claim. PostgreSQL, SQL Server and InMemory SHALL enforce these requests at their supported tiers, preserving provider time, eligibility, selection, independent attempts, fencing and conditional cleanup. A host policy change SHALL NOT rewrite a live claim, extend owner authority or alter a persisted deadline. Preserve direct-call defaults and explicit one-shot limits.

#### Scenario: Continuation and auxiliary reads use different effective limits
- **WHEN** a host sets `ContinuationPumpBatchSize` and `ContinuationClaimLeaseDuration`
- **THEN** the batch SHALL bound each hosted ordinary caller allowance, expired-owner discovery, promotion and inbox sweep, with additional scheduling and worker limits where applicable
- **AND** ordinary continuation reads alone SHALL also apply the grouping read cap and use the continuation lease, preserving stricter provider and fallback bounds

#### Scenario: Outbox and timer claims differ
- **WHEN** `OutboxPumpBatchSize` and `OutboxClaimLeaseDuration` differ from `TimerSweepBatchSize` and `TimerClaimLeaseDuration`
- **THEN** lifecycle, workflow-event and hosted DAG child and ready claims SHALL receive the outbox pair and fenced timers SHALL receive the timer pair
- **AND** preserve selectors, DAG run and observer rules, owner windows, step timeouts and resource review periods

#### Scenario: A worker disappears with a live claim
- **WHEN** a peer uses a shorter lease after restart
- **THEN** existing live claims SHALL retain their recorded expiry, and expired eligible work SHALL be reclaimable under the new duration
- **AND** stale completion or release SHALL NOT affect the replacement attempt

### Requirement: Server workflow writes isolate unrelated instances

PostgreSQL and experimental SQL Server SHALL protect exactly the applicable business decisions on ordinary workflow starts and appends without a schema-wide workflow serialization point or reconstruction or replacement of unrelated workflow histories.

#### Scenario: Concurrent writers discover a changed dependency

- **WHEN** certifying an ordinary start or append against a concurrent binding, control change or takeover
- **THEN** check exclusion, restart and atomic settlement on every applicable provider

They SHALL protect distinct absent and installed wait registrations with a shared identity pin and ordered key-specific exclusion across binding and installation. They SHALL retain the existing catalog, ordering, execution authority, provider-time, expected-version, control, receipt and atomic write-set requirements. Discovery SHALL confer no mutation authority. Writers SHALL restart on dependency drift in the prescribed lock order. InMemory SHALL preserve the same outcomes within one shared development store.

#### Scenario: A new unrelated stream can progress

- **WHEN** one server transaction is paused after taking an instance's write protection and a second connection starts or appends to a distinct instance with no conflicting business keys in the same store
- **THEN** the second operation can commit before the first resumes in a controlled schedule, including the initially empty key range case

#### Scenario: Two starts share a binding

- **WHEN** two callers race with the same start key and matching or conflicting original input
- **THEN** only one binding and instance are accepted and a retry returns the existing accepted result or the specified conflict without partial effects

#### Scenario: Independent wait registrations

- **WHEN** different streams register distinct installed or absent wait bindings while a peer holds a different binding
- **THEN** neither waits for a store-wide writer gate, while same-key mismatches remain fenced and rejected waits install nothing

#### Scenario: A control or identity changes before commit

- **WHEN** takeover, stop, timeout, an earlier dependency, or a conflicting DAG creation wins before an attempted append
- **THEN** the stale writer cannot mutate business facts, release protected capacity or publish a wake, and the existing authority and recovery rules determine rejection or fresh evaluation

#### Scenario: A selective observation is repeated

- **WHEN** a caller inspects a pool, its release evidence or confirmation binding, or lists pools without requesting maintenance
- **THEN** the provider returns a consistent detached view without saving state, advancing a revision or changing a claim

### Requirement: Indexed work selection preserves delivery boundaries

The two server providers SHALL discover workflow work using indexed eligibility metadata without materializing unrelated stream histories. They SHALL retain atomic eligibility, stream exclusion, fair grouped limits, lane separation, durable wakes, attempt-specific conditional disposition, generation fencing, and recovery.

#### Scenario: Concurrent selectors encounter the same work

- **WHEN** checking discovery and disposition with competing selectors or writers
- **THEN** verify the following conditions on both server providers, including empty returns

They SHALL coordinate exclusion across every compatible selector including mixed, direct and legacy callers, rank actual heads before skipping rows, and recheck lease time after waits. A selector guard SHALL NOT require ordinary writers on independent streams to enter the same global critical section. An operation that changes recovery evidence SHALL commit the entire required decision even when it returns no work.

#### Scenario: An eligible stream follows a locked or incompatible prefix

- **WHEN** competing workers select from a queue with a locked head, incompatible work and eligible independent streams
- **THEN** the locked stream's sibling cannot replace its head, incompatible records remain recoverable, and eligible independent heads make fair progress before any permissible extras

#### Scenario: A claim outlives one sibling

- **WHEN** a grouped continuation is partially settled and another selector or stale disposition races a surviving lease or a later generation
- **THEN** the live stream remains excluded and a stale attempt cannot release, consume or poison a newer attempt

#### Scenario: A cross-record decision fails

- **WHEN** a fault interrupts a fanout membership decision, a timer discharge, a DAG notification, a governance fence check or a redrive
- **THEN** each prescribed atomic boundary is complete or absent, and any earlier independent durable obligation remains discoverable with its original identity

### Requirement: SQL Server format replacement preserves obligations offline

A populated predecessor SHALL remain intact and excluded from competing writes during conversion into a distinct SQL Server schema. The target SHALL reject an unsupported format, unverified journal or invariant, incomplete import or uncertain source.

#### Scenario: Opening a converted or restored store

- **WHEN** a SQL Server host attempts to open, write to or recover a target
- **THEN** verify all of the following admission, recovery and rollback constraints

Activation SHALL require independent verification of original identities, payloads, ordered facts, lineage, sequence boundaries, recovery evidence, capacity, delivery and outstanding effects. Every opening and write path SHALL enforce a verified atomic activation marker. Validate raw identities and shape, ordered high-water marks and independently trusted DAG heads and duties. Require fresh authority and monotonic time floors. Reconcile inherited capabilities even when their tokens lack store identity. A restore SHALL fence the old incarnation without reminting inherited evidence. The provider SHALL NOT auto-upgrade, dual-write or silently reset a populated store.

#### Scenario: Conversion stops or evidence is inconsistent

- **WHEN** conversion stops mid-import or a required binding, receipt, projection, sequence or ownership proof cannot be reconciled
- **THEN** no worker can admit on the target and the isolated predecessor and backup remain available for a verified restart or restore

#### Scenario: Target reopens with outstanding work

- **WHEN** a verified target is activated after conversion with outstanding waits, protected duties, timed claims or pending deliveries
- **THEN** recovery can discover each obligation under new authority with its original proof and deduplication identity, and the previous owners and attempts cannot mutate it

#### Scenario: Old capability reaches a fresh host

- **WHEN** a late holder submits its original timer, outbox or DAG handle before or after a fresh claim, including a clock rollback
- **THEN** the target rejects it without altering a current claim, dispensing capacity, or losing an inherited wake

#### Scenario: New work has been accepted

- **WHEN** rollback is requested after new durable acceptance or external effects
- **THEN** operators must use forward recovery or a verified restore reconciling all later activity before admission and cannot simply reopen the old store

### Requirement: Pending confirmation repair survives owner contention and transfer

InMemory, PostgreSQL and SQL Server SHALL commit the accepted identity, release of the complete original grant, disposition evidence and independently discoverable repair duty atomically under the existing governance fences. The workflow checkpoint update SHALL remain a separate owner-fenced operation at the expected version. A deferred update requires authoritative acceptance evidence and either the exact pending duty or proof of completed reconciliation.

#### Scenario: Repair runs after the confirming host disappears

- **WHEN** the confirming host stops immediately after release and the current owner yields, expires or is replaced
- **THEN** an eligible owner discovers the outstanding duty, reloads the current checkpoint and original grant evidence and records the winning confirmation once
- **AND** the duty clears only with the matching checkpoint commit, without replaying the external operation or provider release
- **AND** No delivery or in-process notification SHALL be required for rediscovery.

#### Scenario: Owner changes while repair is being attempted

- **WHEN** the first repair encounters an occupied grant, an advanced workflow version or a completed competing repair
- **THEN** the runtime distinguishes these outcomes, revalidates current evidence when needed and preserves the original caller's committed result
- **AND** an occupied grant with verified pending repair ends the inline attempt without consuming repeated conflict retries
- **AND** A stale owner, late reply or retry SHALL NOT alter a successor grant.

#### Scenario: Deadline or cancellation wins workflow control

- **WHEN** a stop election, timeout, cancellation or terminal commit intervenes between release and repair
- **THEN** the control decision retains priority and repair remains independently discoverable after terminality
- **AND** reconciliation preserves terminal outcome, dependent admission rules and capacity conservation

#### Scenario: Inconsistent or missing evidence

- **WHEN** a receipt has a different holder, instance, token or original ticket group, or the required pending and completion evidence cannot be established
- **THEN** no unverified release is reported as successful, no unverified checkpoint closure is written and unresolved evidence is preserved
- **AND** a partial diagnostic ticket view cannot substitute for the authoritative original grant or override an independently proven receipt

#### Scenario: Repeated interruption and retained data

- **WHEN** a compatible worker opens retained state containing a pending release or an already reconciled confirmation and interruption recurs
- **THEN** it preserves the original proof, prevents premature cleanup and converges on one matching closure once an eligible owner can progress
- **AND** an existing confirmed token remains idempotent through the required retention interval

### Requirement: Ordinary distributed admission commits with dispatch authorization
The provider SHALL atomically serialize permit, start charge, exact attempt checkpoint, dispatch authority, control check and matching wait removal. Each unique physical dispatch SHALL bind store incarnation, partition, resource, policy revision, instance generation, fiber occurrence, instruction, operation, ordinal and current owner fence. Uncertainty SHALL require exact identity reconciliation. User code SHALL require confirmed current authority and run outside provider transactions.

#### Scenario: Concurrent last-slot contenders
- **WHEN** two hosts race for the final slot and start allowance
- **THEN** exactly one can commit authorization, and the other durably waits without any debit or entry
- **AND** a transaction aborted between writes leaves neither dispatch nor charge

#### Scenario: Missing keys and unrelated workflow progress
- **WHEN** the first transaction creating a budget pauses after exclusion and other hosts request the same key and a distinct key in the same partition
- **THEN** only contenders for the same budget serialize on it. A distinct budget and an unrelated workflow append can commit before the pause ends
- **AND** the provider pins the store, reserves discovered keys in a consistent order before instance authority, then revalidates dependencies and samples authoritative time. A changed dependency can restart only before mutation within the original budget

#### Scenario: A parked timed step has no speculative attempt
- **WHEN** a fresh timed step waits longer than its configured step timeout across several scheduler visits
- **THEN** no attempt-in-flight checkpoint or step deadline is committed until the single granting decision. A due workflow deadline prevents entry. An uncertain prior attempt keeps its original ordinal and absolute deadline

#### Scenario: A budget examines another instance's expiring permit
- **WHEN** reclaiming a grant needs the activity of a different instance while that instance is returning or being stopped
- **THEN** all affected keys and owners follow the same exclusion order in both paths. A changed owner set causes rediscovery before mutation. No path holding instance authority acquires an earlier budget reservation

#### Scenario: Restore and mixed versions
- **WHEN** a store is restored with pending waits, charged starts, live grants and a previous decision whose reply was lost
- **THEN** the supported recovery procedure preserves decision identity, charge history, ordering and the last confirmed horizon, fences stale incarnations and rejects incompatible workers before dispatch
- **AND** no ordinary operation changes protected governance records or converts unresolved obligations

#### Scenario: Lost reply and replacement
- **WHEN** the commit response is lost and the same decision is queried more than once
- **THEN** reconciliation returns its existing identity without a second invocation, grant or debit
- **AND** any permitted new invocation uses a new dispatch ID while preserving the existing operation, ordinal and deadline on uncertain redispatch

#### Scenario: Conflicting control or disconnected worker
- **WHEN** an accepted stop, due deadline, stale owner, changed revision or unavailable store prevents confirmation
- **THEN** no unconfirmed body starts, and an uncertain decision is reconciled before redispatch without falling back to a local grant

### Requirement: Durable ordinary waits retain exact identity and a next action
The provider SHALL atomically record a denied occurrence and its ordered wait, eligibility time or release dependency, independent recovery path and safe disposition of the triggering work before relinquishing the last durable delivery. The record SHALL distinguish loop iterations, parallel branches, item occurrences, generations and attempts. Local Durable waits SHALL retain re-admission intent only. Discovery SHALL be bounded, capability-aware and indexed.

#### Scenario: Crash around parking
- **WHEN** the request races a release or the process exits before or after the wait commit
- **THEN** a surviving delivery or recoverable exact wait remains and a concurrent release cannot strand the request
- **AND** replay creates no duplicate queue entry or restart-surviving local slot

#### Scenario: Cancellation races a grant
- **WHEN** a branch loses, a generation ends or cancellation commits while a wake is outstanding
- **THEN** a winning cancellation removes the corresponding pending request before fiber retirement, invalidates the wake and reconsiders the next eligible waiter
- **AND** a prior winning grant follows active-body fencing and return rules without a second release

#### Scenario: Recover after all hosts stop
- **WHEN** every host stops with pending local and distributed requests and a compatible host later starts
- **THEN** that host discovers due work, rechecks current local capacity and preserves distributed queue order and spent starts
- **AND** inconsistent indexes are reconciled against authoritative occurrences without resurrecting terminal work

### Requirement: Outbox marks accept only dispatch outcomes

InMemory, PostgreSQL and SQL Server SHALL accept only Dispatched, Retryable or Poisoned as requested MarkAsync outcomes for any outbox kind. A valid target SHALL still require the current positive attempt, a live claim, existing applicable authority checks and required entry proof at settlement. Invalid targets SHALL return false on an otherwise authorized live claim and SHALL NOT change its state or effects.

#### Scenario: Invalid assignment on a live claim

- **WHEN** a worker requests Pending, Claimed or any undefined value on a live ordinary, internal, untyped or typed record
- **THEN** the request returns false and preserves the attempt, lease deadline, entry proof, identity, payload, retry schedule, failure count, poison details, ledger and successor wakes
- **AND** a subsequent otherwise legal settlement can consume that same attempt exactly once

#### Scenario: Direct settlement and redrive have different authority requirements

- **WHEN** an otherwise eligible direct generation-zero attempt has no ambient worker grant
- **THEN** settlement continues to work and any supplied grant remains subject to incarnation checks
- **AND** a redriven record requires the current attempt and a grant matching the store incarnation, destination and writer key, even if the same worker held a previous generation

#### Scenario: Typed dispatch has not entered

- **WHEN** a matching worker requests an ordinary mark on a typed publication before authorized send entry
- **THEN** even a permitted outcome is refused without fabricating send evidence
- **AND** existing conditional release and authorized materialization failure handling remain distinct

#### Scenario: An invalid target arrives after an authority change

- **WHEN** a worker has lost authority, the attempt was replaced, the caller is canceled or the lease expires during a lock wait
- **THEN** no requested disposition applies and existing cancellation, authority and stale-handle rules retain precedence
- **AND** a matching authorized attempt found expired at settlement is retired under existing rules and cannot revive on clock rollback

#### Scenario: A permitted request can produce a different stored outcome

- **WHEN** a current entered publication reaches its failure limit on a Retryable request
- **THEN** it records the existing terminal poison decision once with the required evidence
- **AND** a repeated mark after a lost reply cannot charge that attempt again or affect a newer claim

### Requirement: Historical invalid outbox states retain their evidence

Providers SHALL preserve the original record and evidence for a persisted undefined outbox state. Operators SHALL have a documented read-only way to identify affected records. Encountering the state alone SHALL NOT authorize dispatch, claim, success, deletion, automatic reset, poison or redrive.

#### Scenario: A store contains a previously accepted unknown value

- **WHEN** a retained store is inspected or reopened with an outbox state outside the defined storage domain
- **THEN** the inspection can identify the affected key, kind, attempt and raw state without exposing the business payload or modifying the record
- **AND** normal recovery neither fabricates delivery proof nor makes that row eligible for another send

#### Scenario: An unknown state prevents destructive maintenance

- **WHEN** an undefined outbox state is the deciding blocker for an otherwise maintainable instance
- **THEN** inspection reports PendingOutboxDispatch and archive and purge recheck the state atomically and return Rejected with that blocker
- **AND** no record is reclassified as Pending and no related evidence is removed, even after an earlier favorable inspection

#### Scenario: A notice cannot be classified during observer cleanup

- **WHEN** unsubscribe or expiry pruning encounters an unknown state among the addressed notices for a run, subscription and boot recipient
- **THEN** the subscription expires normally but the coordinate and its notices remain protected without consuming live capacity or counting a removal
- **AND** bounded scans still advance and wrap, prune unrelated eligible coordinates and resume pruning this coordinate within the normal bound once safe

#### Scenario: The record has a valid nonterminal state

- **WHEN** a persisted row is Pending or Claimed
- **THEN** that value alone is insufficient to classify the row as corrupt and its existing eligibility and expiry rules continue to apply
