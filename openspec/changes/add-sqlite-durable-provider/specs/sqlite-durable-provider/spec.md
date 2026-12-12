## ADDED Requirements

### Requirement: SQLite ownership belongs to one application project
The provider SHALL serve one project per dedicated local file with one active owner. Concurrent workflows, internal drivers, governance participants and application ingress SHALL share that owner. Independent projects MAY use separate files. Network filesystems, multiple live owners and unrelated connections or application tables are outside scope.

#### Scenario: One application runs concurrent workflows
- **WHEN** one SQLite-backed durable host progresses several workflows and accepts application events concurrently
- **THEN** their database operations are serialized safely while the existing runtime permits workflow-body concurrency under its normal host limits

#### Scenario: Independent projects run together
- **WHEN** two application hosts select different dedicated database files
- **THEN** their ownership, durable identities, queues, and recovery remain independent without a process-global provider singleton

### Requirement: SQLite registration exposes one immutable path profile
The provider SHALL expose only the path profile through `OrcaCore.Providers.Sqlite.SqliteDurableProviderOptions` with one public constructor `SqliteDurableProviderOptions(string databasePath)`, one get-only `string DatabasePath` and `OrcaCoreSqliteProviderServiceCollectionExtensions.AddOrcaCoreSqliteDurableProvider(IServiceCollection, SqliteDurableProviderOptions)` returning `IServiceCollection`.

#### Scenario: Registration precedes initialization
- **WHEN** options are constructed and registered
- **THEN** construction validates a nonblank path and captures its absolute form once, registration freezes the profile without opening files, creating directories or starting workers, and only the same role and profile may register twice
- **AND** null options, conflicting roles or profiles and partial ports fail before service mutation, with no schema, connection-string, binder, raw-connection, codec or durability-downgrade overloads

#### Scenario: Working directory changes after options construction
- **WHEN** an application constructs options from a relative file path and later changes its working directory
- **THEN** registration and startup continue to target the originally captured absolute database path

#### Scenario: A conflicting provider is already registered
- **WHEN** SQLite registration encounters another durable role, different SQLite options, or manually registered provider ports
- **THEN** it rejects the composition without leaving a partial SQLite role

#### Scenario: A path cannot supply durable local storage
- **WHEN** configuration supplies a memory/temporary sentinel, URI/connection-string input, or a known network path
- **THEN** profile validation rejects it rather than substituting temporary, shared-cache, or in-memory storage

### Requirement: SQLite enforces exclusive database lifetime ownership
The worker SHALL verify exclusive SQLite ownership on one non-pooled private-cache connection before readiness, schema writes or durable acceptance and hold it through worker completion and connection close. Paths, mutexes, lock files and timestamps SHALL NOT substitute for file ownership.

#### Scenario: Ownership ends
- **WHEN** initialization fails or the owner shuts down
- **THEN** it releases resources in dependency order and a contender must fail within a finite startup budget while the file remains owned
- **AND** after abrupt process death a replacement can recover without deleting journals

#### Scenario: Another service provider targets the live file
- **WHEN** a second independently constructed provider attempts to initialize the database already owned by a running host
- **THEN** the second provider reports ownership/startup failure within the tested budget and the first host's committed state is unchanged

#### Scenario: Two processes use aliases of one file
- **WHEN** separate processes target supported path aliases referring to the same physical database
- **THEN** exactly one obtains database ownership and the other performs no durable acceptance

#### Scenario: The owner is terminated abruptly
- **WHEN** the owning process dies while a journal exists and a fresh host later opens the file
- **THEN** the new host obtains ownership and performs SQLite recovery without treating process death as proof that protected external work stopped

### Requirement: SQLite schema and stored values preserve provider integrity
SQLite SHALL create indexed native tables, an ownership/schema marker and a digest-bound migration journal transactionally. Reject foreign nonempty files, unsupported versions, altered migrations and malformed records without reset or partial installation. Exclude legacy import, compatibility ALTER TABLE and rewriting all history on each mutation.

#### Scenario: Durable values cross the storage boundary
- **WHEN** the provider stores and reloads opaque payloads and checkpoints
- **THEN** bytes and format IDs remain exact and fingerprints, matching keys, checksums, sequences and timestamps retain their contractual precision and identity without normalization, folding or truncation

#### Scenario: Database creation is interrupted
- **WHEN** a process terminates during first-create schema or journal installation
- **THEN** a replacement initialization sees either the complete recognized schema/journal or an uncommitted creation that can be retried atomically

#### Scenario: Migration content changes under an applied identifier
- **WHEN** a database records a migration identifier whose stored digest differs from the selected embedded script
- **THEN** startup fails before progression and preserves the database for investigation

#### Scenario: Values differ only by case or payload bytes
- **WHEN** records contain ordinally distinct strong keys or different fixed-codec payload bytes
- **THEN** lookup, uniqueness, conflict detection, and round-trip recovery preserve those differences exactly

### Requirement: SQLite acknowledgements follow atomic durable commits
SQLite SHALL commit an expected-version batch atomically or leave no effects. Inbox, fanout and start-or-deliver mutations SHALL include all related records. Claims preserve selectors, fences, receipts, retries and idempotency. Acknowledge only committed work and distinguish storage failure from logical conflict.

#### Scenario: A caller loses the commit response
- **WHEN** commit status is ambiguous or cancellation follows a known commit
- **THEN** reconcile through durable identity and receipts without treating cancellation as rollback
- **AND** readiness requires verified WAL, synchronous=FULL and foreign keys without silent downgrade

#### Scenario: A workflow transition loses a version race
- **WHEN** two logical drivers submit different transitions against the same expected stream version
- **THEN** exactly one commits and the other receives the existing conflict result without partial checkpoint, inbox, outbox, or projection effects

#### Scenario: A process dies around acknowledgement
- **WHEN** the process terminates before commit or after commit but before returning success
- **THEN** recovery observes either no mutation or the complete mutation, and identity-stable retry reconciles the committed outcome

#### Scenario: Durability settings cannot be established
- **WHEN** startup cannot read back the required journal, synchronization, or foreign-key configuration
- **THEN** it fails before reporting the provider ready or accepting work

### Requirement: SQLite database work has bounded admission and honest cancellation
SQLite SHALL serialize native connection, command, transaction and reader operations on one owned worker with fair bounded admission and finite busy and command budgets. Preserve asynchronous port signatures without promising asynchronous native I/O.

#### Scenario: A transaction is executing
- **WHEN** other work or shutdown arrives
- **THEN** keep user callbacks, continuations, workflow steps, mappers, sends and capacity waits outside the transaction and preserve the actual outcome on cancellation
- **AND** shutdown closes admission, settles accepted work and disposes native resources on the worker only after execution exits

#### Scenario: The database queue is saturated
- **WHEN** concurrent workflows fill the bounded database queue
- **THEN** callers receive cancellation-aware backpressure, pending work remains observable, and no accepted durable work is silently discarded

#### Scenario: A queued operation is cancelled
- **WHEN** its caller cancels before the database worker starts it
- **THEN** the request has no persistent effects and consumes no later queue turn that can mutate state

#### Scenario: Shutdown overlaps an executing native command
- **WHEN** the host stop budget elapses while the owned worker is still executing SQLite work
- **THEN** lifecycle reporting records incomplete/failure and the connection remains owned until safe command/transaction completion and disposal

### Requirement: SQLite implements every workflow and messaging provider port
SQLite SHALL durably implement `IWorkflowEventStore`, `IWorkflowInboxStore`, `IWorkflowStartIdempotencyStore`, `IWorkflowOutboxStore`, `IWorkflowProjectionStore`, `IWorkflowOperationalStore`, `IWorkflowProviderMaintenanceStore`, `ITimerScheduler`, `IResourcePoolStore` and `IDurableResourceGovernanceStore`, including route and target inboxes and disjoint internal and external outboxes.

#### Scenario: The durable host resolves the role
- **WHEN** registration succeeds
- **THEN** one complete non-development-only IDurableProviderRole supplies all ports with no no-op or local authority fallback
- **AND** supported workflows, retries, deadlines, cancellation, continue-as-new, queries, recovery and identity-stable at-least-once effects keep their existing semantics

#### Scenario: A wait and its timeout race after restart
- **WHEN** a recovered workflow receives both a matching accepted event and a due timer
- **THEN** existing runtime/provider fencing selects one valid continuation and retains the losing record's correct ownership outcome

#### Scenario: A callback-only host hands off to an engine host
- **WHEN** the callback-only owning host accepts an input-bound start intent, closes the database, and a later engine host opens it
- **THEN** the engine resumes that exact accepted intent and event without broker redelivery, a changed payload binding, or a concurrent standalone callback host

#### Scenario: An outbound send is ambiguous
- **WHEN** delivery succeeds externally and the process dies before recording its acknowledgement
- **THEN** recovery retries the same outbound EventId through the application dispatcher and never exposes an internal continuation record to that dispatcher

### Requirement: SQLite governance preserves protected obligations
SQLite SHALL commit a whole expected-version governance batch or conflict without effects. Preserve defensive copying, format, checksum, sequence continuity, multi-pool atomicity, queues, resize and review history, quarantine, reconciliation, stop-confirmation bindings and tombstones. Single ownership, expiry, cancellation or process death alone SHALL NOT authorize reclaiming protected work.

#### Scenario: A multi-pool reservation is interrupted
- **WHEN** a crash occurs while recording a request spanning multiple resource pools
- **THEN** recovery sees either the complete reservation/obligation or none, with no partial capacity allocation

#### Scenario: A replacement host finds an uncertain protected lease
- **WHEN** restart recovers an obligation without the contractually required stop or release evidence
- **THEN** the obligation remains held or quarantined for reconciliation rather than being freed because the prior owner died

### Requirement: SQLite full support includes durable DAG parity
SQLite SHALL certify the shared OrcaCore.Dag.Hosting bridge without a private child API. Preserve typed streams, record and checkpoint framing, graph/input/output presence and bytes, compact history, receipts, admission and node indexes, FIFO fenced short turns, hard deadlines, subscriptions, discovery, partitioned outbox and deterministic child start/join/cancel recovery.

#### Scenario: Logical owners compete
- **WHEN** drivers compete in one application or a new boot takes over
- **THEN** the approved durable DAG progression fencing and recovery rules apply across both schedules

#### Scenario: A DAG run resumes from the SQLite file
- **WHEN** a fresh owning host opens a database containing a partially completed DAG and its parked children
- **THEN** it reconstructs the committed run/node/input/output state, reattaches to stable child identities, and completes through the shared runtime bridge

#### Scenario: A stale turn attempts a mutation
- **WHEN** a stale, expired, or previously consumed logical owner submits an append after another eligible same-host owner or replacement boot has progressed
- **THEN** SQLite rejects the stale fence without changing run events, checkpoints, receipts, node state, or notifications

#### Scenario: Only workflow evidence is available
- **WHEN** workflow tests pass before the SQLite DAG suite has qualified the real file
- **THEN** the provider retains only the workflow milestone and full qualification stays open

#### Scenario: A cancellation operation is replayed
- **WHEN** the original request is retried after a turn change with matching identity and fingerprint
- **THEN** SQLite returns the original result without another append or outbox mutation, rejects a fresh second barrier, and preserves readable historical V1 records

#### Scenario: An observer already has a usable wake
- **WHEN** a later version commits while a live generated notice exceeds the accepted cursor
- **THEN** the provider preserves that notice, its attempts and claim expiry and enforces the current per-run subscription limit across boots

### Requirement: SQLite operations preserve journals and retained ownership
Statistics SHALL be read-only. Maintenance SHALL use bounded batches, honor reference, lease, inbox and outbox retention, protect active or uncertain obligations, expose backlog, queue and checkpoint pressure through BCL diagnostics and never remove live WAL or shared-memory files.

#### Scenario: Operators prepare a backup
- **WHEN** the provider stops and releases the file
- **THEN** the runbook requires a consistent SQLite backup, exclusive restore, schema and definition validation and demonstrated resume without a new public backup API

#### Scenario: Retention meets a pending outbox or protected lease
- **WHEN** maintenance inspects a terminal workflow with unresolved messaging or protected obligations
- **THEN** the existing blocker prevents removal and the obligation remains inspectable

#### Scenario: A checkpoint fails after a successful commit
- **WHEN** WAL checkpoint maintenance cannot complete after a transaction has already committed
- **THEN** the commit remains acknowledged as committed, pressure/failure is observable, and SQLite journal state is preserved

#### Scenario: A stopped-host backup is restored
- **WHEN** a consistent matching-schema backup is restored while no provider owns the destination and a fresh host starts
- **THEN** pending waits, timers, messages, workflows, and supported DAG runs resume under their existing identity and redelivery guarantees

### Requirement: SQLite qualification uses exact real-file evidence
SQLite SHALL pass shared logical certification and real-file schema, restart, crash, ownership, cancellation, disposal, contention, disk-full, read-only, malformed-state, retention and application tests. Map each server-only scenario explicitly to applicable same-host and sequential boot evidence. Deployment exclusions SHALL NOT excuse missing logical invariants.

#### Scenario: Qualifying a deployment profile
- **WHEN** reviewing the exact package feed
- **THEN** run untrimmed .NET 10 JIT package consumers on native Windows x64 and Linux x64, verify the pinned SQLite build and source identity against the reviewed WAL-reset fix and 3.51.3 minimum, and check isolation of native assets
- **AND** report workload, hardware, durability settings, thresholds, latency, throughput, timer lag, recovery cost and history and WAL growth without inferring power-loss or Native AOT qualification

#### Scenario: An in-memory SQLite lane passes
- **WHEN** tests succeed only with an in-memory database or one continuously open test host
- **THEN** they provide no evidence for file durability, independent-process ownership, or restart support

#### Scenario: A package restores a different native SQLite build
- **WHEN** actual native version/source identity differs from the qualified tuple or is below the required fixed-version floor
- **THEN** package qualification fails rather than relying on the managed package version as proof

#### Scenario: Full support is proposed for release
- **WHEN** final SQLite approval is requested
- **THEN** reviewed evidence covers all workflow and DAG obligations in the supported single-application scope, native/runtime/package identity, the measured operating envelope, and all unresolved limitations without treating passing tests as approval
