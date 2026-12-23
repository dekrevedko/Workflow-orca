## Context

[Proposal](proposal.md) · [Measurements and reproductions](artifacts/measurements.md) · [Canonical changes for review](artifacts/contracts.md)

Based on `045b4caa` after PR #141. This revisits F07 and the storage part of F08 in the [earlier architecture review](../../../docs/implementation/architecture-remediation-plan-2026-11-16.md). The [support decision](../scope-sqlserver-provider-support/proposal.md) stands. SQL Server is experimental. A faster design needs its own correctness and scale qualification. The [broader performance campaign](../qualify-runtime-performance-and-contention/tasks.md) still owns sustained runtime and retry studies.

**Recommendation.** Keep the execution owner per workflow. Change the SQL Server storage boundary first. Start with the isolated pool read correction, then prove the keyed workflow store in one schema before converting any existing data. The immediate release recommendation remains PostgreSQL for production.

### What is coupled today

The engine grants authority per instance. SQL Server then makes many unrelated instances contend for one physical write. The two decisions protect different things. Execution ownership remains necessary. The shared document turns a local decision into schema-wide work.

1. [Start and append](../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStore.Dag.cs#L26-L65) take the instance authority before the workflow document. The [authority initializer](../../../src/OrcaCore.Provider.Abstractions/RelationalInstanceAuthority.cs#L100-L117) uses `UPDLOCK,HOLDLOCK` to protect an absent key, then reads the row under exclusion. Distinct new IDs can cover the same index gap. An existing owner can also block legitimate work on that same instance.
2. The [document transaction](../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerStateDocumentStore.cs#L80-L127) is serializable. It takes a transaction-owned exclusive application lock named for the schema and `workflow`, validates, restores, applies, captures and writes before commit. The [snapshot](../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStateEngine.cs#L134-L184) contains streams, checkpoints, starts, inbox, outbox, timers, projections, subscriptions and recovery. Long work behind this lock prolongs earlier key locks. The 5 s waits and 10 s operation budget expose that coupling. They do not cause it.
3. [Filtered claims](../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStore.cs#L303-L340) can read and replace only the outbox JSON. They share the document lock and still process the queue. [Inbox and backlog selection](../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStore.Selection.cs#L22-L74) can load the snapshot even for limited results. Expired-work discovery already uses authority metadata. Keep that distinction.
4. [DAG](../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStore.Dag.cs#L158-L195) already stores run events and leases separately. Workflow collision checks, notifications and observer pruning cross into the document. [Governance](../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerResourceGovernanceStore.cs#L118-L146) has a different document and can read workflow history to validate a fence. These are migration dependencies even when the benchmark uses neither feature.
5. [Pool inspection](../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerResourcePoolStore.cs#L20-L61) uses the same write helper as a grant. Each observed lookup or list persisted a revision. This is an independent cleanup opportunity. It cannot explain the no-pool startup failure.

The observed dependency can be reproduced with two independent connections and a blocker. Arrows denote a wait. The last pair shows the desired ordering for two genuinely independent writes.

```text
Today     Start B → gap reserved by A → workflow document held by another writer
Key only  Start B → same shared workflow document
Target    Start A → authority A → head A and its touched records → commit A
          Start B → authority B → head B and its touched records → commit B
```

A matching start key, conflicting route membership, shared grant or other common dependency still requires coordination. The target may serialize those decisions.

[Two independent hosts in one schema](artifacts/measurements.md#two-independent-hosts-using-the-actual-providers) reproduced both dependencies. PostgreSQL completed all six disjoint starts while A paused. SQL Server completed none. Keyed initialization let all three starts through the first barrier but all three still waited behind the workflow document during append. Matching start keys converged correctly in every configuration.

### Differences worth retaining

| Store | Current behavior and risk | Decision |
| --- | --- | --- |
| PostgreSQL | [Typed records](../../../src/OrcaCore.Providers.PostgreSql/Migrations/001_initial.sql), [transactional per-key append](../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.cs#L194-L444), conflict-safe insertion and locked authority reads. A [continuation-only advisory lock](../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.cs#L1338-L1355) protects exclusion across rows for one stream. [Ranking](../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.ContinuationClaims.cs) can materialize a large eligible set. | Reuse logical records and invariants. Measure selection work and lock wait at high backlog before narrowing this guard. Preserve current semantics in this change. |
| PostgreSQL resource pools | [Acquire, release and expiry](../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlResourcePoolStore.cs#L155-L370) use exclusive table locks. A release can promote queued requests spanning several pools. The governance stream is a separate protocol. | Investigate the affected pool and FIFO set separately. A lock per named pool alone can split atomic grants or skip a waiter. Require overlap and promotion tests before changing it. |
| InMemory | [Collections under a process gate](../../../src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.cs#L26-L59) and [authority under that gate](../../../src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.Authority.cs). No network, disk or multi-process durability. | Keep the simple atomic development reference. Compare outcomes against relational stores. Split locks only with evidence that process contention matters. |
| Future SQLite | The [existing design](../add-sqlite-durable-provider/design.md) already specifies native record tables, exclusive ownership for one application, one bounded file worker and restart. | Keep those constraints. Test fixed work per key and fair queued access. Parallel commit of disjoint writers is a server criterion only. Reconcile any later SQLite contract additions before its own approval. |

## Goals / Non-Goals

- An ordinary start or append touches its explicit dependency set. Retaining unrelated histories must not increase workflow payload reconstruction or rewrite work. Distinct server instances can commit concurrently when they share no business key.
- Preserve complete provider roles, observed order, exact identifiers and payload bytes, execution fences, wait and event semantics, timer and claim attempts, protected obligations, DAG identity, recovery and operator visibility.
- Preserve the current provider APIs, defaults, support tiers and package boundaries. No distributed SQLite, shared relational provider package, second source of truth, broker, new execution engine or extension of RC scope. This design does not change scheduling, resource supervision or a specific cancellation path.

## Decisions

### 1. Share business constraints and test vectors. Own SQL in the adapter.

Keep `InstanceAuthority`, `WorkflowWriteSet`, catalog identity, claim budgets and the existing provider ports. Extract only duplicated deterministic validation or comparison rules that can operate on the touched records. A provider owns its transactions, SQL, time reads, execution plans and diagnostics. Keep one transaction object across internal operations of a commit. No new public unit of work, universal repository or in-memory simulation of the whole database.

The provider must explicitly classify reads, commands and maintenance. A getter cannot increment a revision. Keep potentially mutating operations such as expiring a redrive, releasing a ticket or refreshing stuck state on the write path. Retain one committed view, cancellation and detached result semantics. Test a concurrent grant, release and evidence lookup before treating a getter as safe.

### 2. Use typed keys and immutable payloads in SQL Server

The following are logical families. Final DDL must account for every field in the existing snapshot, authority, catalog and DAG contracts. Keep structured payloads where their contents are opaque to dispatch. Promote fields used for ordering, predicates, joins, uniqueness and fencing to typed columns. Do not store a full copy of an instance's history in a mutable head.

| Family | Identity and access path | Atomic responsibility |
| --- | --- | --- |
| Store, catalog and aggregate identity | Existing incarnation and protocol, canonical binding bytes with collision comparisons, unique aggregate ID with workflow or DAG kind | Reject incompatible stores and conflicting kind, including simultaneous first creation. Preserve original evidence coordinates across restore. |
| Authority and stream | Existing authority by instance and recovery index, one head per stream, unique facts by stream and version, checkpoint by instance | Validate current owner, epoch, control, provider time, version and lineage. Save required authority observations on rejected decisions as specified. No partial business writes. |
| Start, route and inbox | Exact start key and input binding, pending intent, unique event envelope, route revision, membership, frozen recipient keys, stable acceptance and retry order | Protect empty predicates and start-or-deliver decisions. Preserve one identity, all selected recipients or none, matching, deduplication and retained receipts. |
| Projections and timers | Instance summary, active waits by exact route and instance, history by instance and position, timer identity and due/claim index | Update together with authoritative facts where required. Keep operational snapshots side-effect free. |
| Outbox, failure and repair | Stable record ID, kind, target, eligibility, provider-time expiry, original ordering, per-stream exclusion, attempt and generation, failure episode, audit and receipt indexes | Preserve all lanes and independent dispatch. A release, poison, redrive or receipt applies only to the authorized attempt and episode. Protect unresolved records against retention. |
| DAG and resources | Existing relational DAG records and leases. Use the same typed workflow outbox, identity guard and point lookups for workflow proofs | Preserve run boundaries, first usable wake, recipient fencing, governance validation, stop proofs and promotion. Never collapse separate durable disposition commits into one. |

Use ordinal comparison with explicit length for strong keys including trailing spaces and case distinctions. For long keys use indexed digest lookup plus exact original bytes and collision handling. Keep opaque binary payloads exact. Verify ordering independently of native GUID sort order. Choose an index only for a named access path. Measure index maintenance, log writes, reads and plan stability as well as wall time.

### Query and index budget

The [Marten, Polecat and Fisher prototype](artifacts/marten.md) informs the following native access paths. Maintain metadata in the same commit as its payload. Reject drift at import, verification or claim rather than dispatching under inconsistent metadata. Measure skew, plan shape, write cost and index size for every candidate.

| Operation | Seek and order | Validation |
| --- | --- | --- |
| Tail and checkpoint | Stream ID then position, checkpoint by instance | Match head, lineage, durable version and exact bytes |
| Pending claim and live exclusion | Lane, state, due or turn, stable ID. Separate stream, kind, state and expiry probe | Authoritative head, existing live lease, binding, eligibility and generation |
| Timer | State and due or claim expiry then timer identity | Clock, claim attempt and wait ownership |
| Recovery | Authority recover-at, instance and partition, activation and missing-binding repair keys | Match manifest bytes, current incarnation and provider time |
| Inbox, membership and failures | Route or recipient, order, due time and stable ID, with separate open-episode index | Exact canonical bytes, target membership, generation and receipt |
| Observers and governance | Recipient, run, subscription and expiry, exact workflow head | Subscription fence, control, grant and protected obligation |

### 3. Preserve ordered exclusion and make independent initialization possible

`PR-080` and [the existing lock order](../../../docs/specs/10-provider-model-and-extensibility.md#execution-authority-and-provider-transactions-du-022060-dr-035038) govern all access paths. Pin and verify the store where required. Discover keys before mutation. Acquire applicable shared catalog, route, start, fanout and aggregate identity keys in canonical order, sorted instance authorities, ordered workflow records, governance partition, then exact claim and receipt records. Recheck after exclusion. Roll back and rediscover if any earlier key, affected membership, revision, prefix or generation changed. A preliminary read grants no authority.

For a new SQL Server instance, prefer a transaction-owned key scoped to the actual store, purpose and full instance ID to serialize missing-row creation. Use an exact seek without a long-lived empty-range reservation for the existence check, a unique key as backstop and a locked reread before any decision. Existing authority, time and incarnation checks still apply. Treat a failed lock acquisition as a storage failure. Do not blindly retry ambiguous commits. Verify key naming across schema aliases, normalization, maximum lengths and concurrent stores. Compare with an insert-first uniqueness strategy under the target isolation settings before choosing production SQL. Do not relax isolation globally. The disposable key change only tests the mechanism.

The same discipline must cover absent start keys, event identity, empty routes, DAG collisions and first head insertion. A same-key race must see a single accepted binding or a defined conflict. Protect absent predicates explicitly. A global idempotency table or an accidental serializable range scan can reintroduce the same convoy. Preserve semantic ordering where acceptance order is observable. Never infer commit order from a sequence allocation alone.

The store identity is a shared pin for normal work. Replace the exclusive store-row writer lock in catalog binding and wait preparation on both server providers. Bind, prepare and install must reserve the same canonical digest in the same order before authority, verify original key and binding bytes, and hold exclusion through the decision. Check absent and installed keys. A rejected wait cannot install a new binding. Keep fanout and empty-set predicates serialized where their membership actually overlaps. Pass the run ID to the common aggregate-kind guard before either creator enters workflow records.

### 4. Bound the amount of work performed while claiming

1. Discover eligible IDs from indexed metadata using provider time, current incarnation, partition, target, binding, due time, state and expiry. Exclude a live continuation lease for the same stream before ranking. Keep incompatible work repairable.
2. In one short transaction select an eligible head per distinct stream, then bounded extras in fair rounds. Recheck under exclusion. A locked head cannot promote its sibling. Maintain the current trusted singleton rules for untagged records. Do not exclude another compatible stream behind a long ineligible prefix.
3. Acquire a common continuation-selection guard for every supported selector that can return a continuation, including direct, mixed, delegated, legacy and grouped paths. Use the current PostgreSQL continuation-only guard as the starting point. Rank true heads and check live leases before skipping locked candidates. Never apply a skip hint to the input of the live check or head ranking. Sample provider time again after waiting and validate through the atomic lease write. It coordinates competing selectors only. It cannot cover ordinary appends, unrelated lanes, workflow execution or external calls. If used, enter before taking claim-row locks and never acquire it from a writer holding a preceding conflicting lock. Prove the acquisition graph with recovery and maintenance. Measure time behind it before considering finer gates.
4. Commit attempts, expiry and order changes atomically, then return detached results. Settle conditionally by exact attempt and generation. Preserve exclusion until the last live member expires or settles. An interrupted drain must leave a durable wake. Timeouts do not prove physical return of a protected action.

Validate SQL Server plans with both supported database read modes or explicitly restrict and diagnose unsupported settings. [SQL Server READPAST](https://learn.microsoft.com/en-us/sql/t-sql/queries/hints-transact-sql-table?view=sql-server-ver16#readpast) can skip row locks while waiting on a page. [PostgreSQL SKIP LOCKED](https://www.postgresql.org/docs/current/sql-select.html#SQL-FOR-UPDATE-SHARE) is appropriate for queue selection with a recheck. Neither establishes stream-wide exclusion on its own. Check starvation, lock escalation, deadlock victims and writer interference with actual plans and controlled barriers.

### 5. Stage changes by evidence

| Option | Judgment |
| --- | --- |
| Longer waits, smaller admission windows, more workers | Can move the point of failure. Leave timeouts and fairness controls intact. |
| Keyed authority initialization alone | Removes one source of blocking. Failed the full 96-start workload while the document remained. Include only alongside storage isolation and race tests. |
| Independent schemas | Useful experimental control. Breaks the single logical namespace for start keys, routes, fanout, pools and DAG identities without a new cross-schema protocol. Do not prescribe automatic sharding. |
| Mutable JSON per instance | Viable for a bounded checkpoint. Rewriting retained history still grows with that instance. Shared dispatch and cross-instance decisions need separate records regardless. |
| Typed heads, append-only facts, separate indexed work | Recommended. Slightly more DDL and explicit transactions. Bounds payload work and supports direct recovery and queue access. Keep one current snapshot where it is already the domain unit. |

Near term, isolate pure SQL Server pool reads in a separately tested checkpoint. Include repeatable-read PostgreSQL pool views covering definitions, tickets, waiters, expirations and audit consistently, and deep detachment of InMemory requirements at enqueue and all returned values. Keep the separate table-lock question open. Next, build an unregistered native SQL Server path and prove first creation, append and ownership under contention. Complete the entire role and offline converter before switching registration. Preserve the governance partition document and separate pool document in this first cut. Replace only their dependencies on a whole workflow snapshot with exact reads and checks in the same transaction.

Follow-up before any SQL Server promotion, benchmark a partition head and indexed immutable governance records against the current `PR-017` path with fixed live state and increasing retained history. Keep the atomic multi-pool partition, checksums, current-record validation, quarantines and stop receipts. A separate reviewed change owns that conversion and any revision of `PR-017`. Also quantify PostgreSQL backlog ranking and pool-table exclusion separately. Neither is a prerequisite for the SQL Server start fix.

## Risks / Trade-offs

- **A document implicitly covered hidden dependencies.** Map every operation to its read, validation and write sets before removing the lock. Pin conflicting and independent sessions in tests. Include operational queries, retention, redrive, timers, projection import, callback-only ingress and DAG maintenance.
- **More tables can trade CPU for round trips or new hot indexes.** Batch related writes within one transaction. Measure calls, logical reads, WAL or log bytes, allocation, blocking and tail latency alongside success, fairness and drain. Retain realistic skew, arbitrary history and cold-start controls.
- **Mixed formats can accept competing histories.** Isolate credentials and endpoints, reject incompatible journals on every role and require a fenced offline cutover. A new schema name alone cannot stop a worker writing to the old one.
- **Admission or cancellation around commit can be ambiguous.** Distinguish rejected work, known rollback, committed result and unknown outcome. Reconcile with original identities and receipts before retry. Do not release capacity because a caller timed out.

## Migration Plan

1. Inventory and freeze a supported source digest, complete target first-create schema and conversion manifest. Preserve the existing journal unchanged. No in-place compatibility DDL, startup conversion or mixed writers. Provision a new empty target with its own verified journal. Test the current [constraint guard](../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerSchema.cs#L52-L86) and its replacement against missing, disabled or untrusted invariants.
2. Stop admission and all writers including callbacks, operators, repair, dispatchers and maintenance. Drain or explicitly reconcile claims, in-flight effects and capacity. Verify exclusion and a restorable backup. Abort if any required source proof is missing, ambiguous or inconsistent.
3. Offline, validate source formats and import original payload bytes and identities into isolated target records. Preserve immutable event streams, checkpoint lineage, route order, memberships, receipts, pending starts, projections, timers, claims, generation counters, protected evidence, capacity, DAG records, observer obligations, catalog and governance. Set sequence high-water marks and restore under a fresh incarnation. Fence old owners and attempts. Keep historical proof coordinates intact. Make interrupted imports restartable without double application.
4. Independently compare counts, exact typed identities, ordered digests and semantic replay per stream. Verify queue ordering, deduplication, canonical bindings, tombstones, due work, operator visibility, DAG projections and capacity conservation. Restore recovery wakes under fresh authority. Mismatch keeps the target offline.
5. Switch once after independent review and rehearsal. Before any new durable acceptance or side effect, a verified isolated predecessor can resume under the existing restore rules. After acceptance use forward recovery or an independently reconciled restore. Never reconnect old binaries, blindly replay external effects or discard post-backup work.

### Conversion safety conditions

- The initial supported source is a quiesced `045b4caa` store with `001_initial` digest `ef7eaa4f46504502d892b21d9a4cade29f388cbb19f8c50a4e76791a64cb6e54` and matching actual shape. Reject unknown or altered schemas. Validate raw JSON structure and required fields, duplicate properties and duplicate logical identities before normal deserialization. Preserve byte payloads directly, without a restore/capture round trip. No silent defaults for missing recovery or subscriptions. Honor only the existing PR-017 legacy governance exception. Preserve acceptance and worker-turn high-water marks even when the largest retained identity is smaller.
- Use distinct creation and import modes. Atomically initialize a conversion target as blocked. Bind its activation record to verified source identity and snapshot, target, incarnation, journal, shape, progress and independent reconciliation. Exclude every other principal until activation. Require the same guard for ordinary and callback hosts, direct provider access, repair, maintenance and all writers. Recheck under exclusion and atomically publish once. A missing marker in an existing schema, uncertain switch or changed snapshot blocks admission and any predecessor rollback.
- Rebuild authority with the new Store, monotonic epoch and time floor, no usable old grants, and rediscovered wakes. Preserve the historical dispatch and settlement proofs, receipt coordinates, bindings and outstanding duties exactly. Require reconciliation and retirement of inherited live and expired capabilities before activation. Reject unprovable sources. Advance attempt or generation on reclaim without reusing an earlier token. Test old timer and outbox complete, mark and release, including generation zero, before and after reclaim and under clock rollback. Drain DAG turns, requests and observer handles or invalidate them with durable fences. Preserve PR-084 attempt semantics. PR-082 applies on either restore branch.
- Verify DAG heads against a trusted independent inventory bound to the backup, with complete operations, exact reducer replay, duties and projections. Coherently missing suffixes can fool row-for-row comparison. Reject disagreement without automatic repair. Replace the predecessor document dependency in the DAG inventory, fingerprint, verification and duties paths with every actual target table and keyed duties. Exercise explicit PR-083 repair only on a quiesced target with a verified same-format backup. Live timer or outbox obligations and altered child facts must still block unsafe repair.

## Open Questions

- Which missing-key mechanism is best under the supported SQL Server configurations and plans, including contention on an existing key? Resolve with the deterministic schedules and full integrated candidate.
- Which versions of populated experimental SQL Server stores can be verified from retained evidence? Declare a precise import matrix. Leave any unsupported source intact and offline for a supported operator path.
- What sustained throughput and tail objectives represent production? Freeze them separately before qualification. The 96-start case is a regression test. It makes no capacity promise.
