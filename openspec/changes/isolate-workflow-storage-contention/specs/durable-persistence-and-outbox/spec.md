## MODIFIED Requirements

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

## ADDED Requirements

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
