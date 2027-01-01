# 10. Provider Model & Extensibility Requirements (PR)

Scope: the pluggable infrastructure boundary — what providers implement, what the engine
owns, and the invariants every provider must satisfy.

## 10.1 Principles

### PR-001 Interface-first extensibility
When a capability can reasonably vary by runtime, infrastructure, or integration boundary,
it SHALL be modeled behind a contract rather than a hard-coded implementation: persistence,
message dispatch, timer scheduling, outbox pump observability/retry timing, and future
operational hooks. Payload serialization is intentionally not variable in v1: the engine owns
one nonreplaceable codec format, `orcacore-json-v1`.

### PR-002 Engine owns semantics; providers supply capabilities
Product semantics (matching rules, dedup, serialization of execution, lifecycle) are
engine-owned and provider-neutral. Provider contracts expose the capabilities the engine
needs; broker/database specifics MUST NOT leak into workflow definitions or public
management semantics.

### PR-003 No hard infrastructure dependency
The library SHALL run with zero external infrastructure (in-memory providers) and SHALL
support relational databases, document databases, and message brokers (RabbitMQ, SQS,
Kafka, …) through adapters without changing workflow definitions.

### PR-004 Package tiers and dependency direction
The exact first-release package/project manifest SHALL be `OrcaCore`, `OrcaCore.Core`,
`OrcaCore.Engine.Ephemeral`, `OrcaCore.Runtime.Protocol`, `OrcaCore.Provider.Abstractions`,
`OrcaCore.Engine.Durable`, `OrcaCore.Durable.Hosting`, `OrcaCore.Providers.InMemory`,
`OrcaCore.Providers.PostgreSql`, `OrcaCore.Dag`, and `OrcaCore.Dag.Hosting`, plus outward-only
companion applications and internal test support. `OrcaCore` is the primary application
contracts/authoring package, not a dependency-only meta-package.
`OrcaCore.Runtime.Protocol` owns durable commands, committed facts, checkpoints, and
envelopes. `OrcaCore.Provider.Abstractions` owns provider ports, commit DTOs, and certification
contracts and MAY reference Runtime.Protocol because providers persist protocol records. The
reverse edge is forbidden. Application packages SHALL reference neither advanced package and
SHALL expose no advanced type in public signatures. Engine/runtime implementations MAY
reference both advanced packages; provider Adapters SHALL reference no engine implementation.

### PR-005 DAG and external integration boundary

Current Task 8.6 extension: doc 17 §17.2.6 adds exactly two internal public-handle constructors
to the existing fifteen runtime-view members (three non-public types, seventeen members, no new
friend). Typed validation stays in Dag, projection in Dag.Hosting, and run-input losslessness,
stored binding/integrity verification and opaque values on the durable side. The owner authorized
one combined uncommitted implementation target for final independent review. Earlier dated
runtime-view approvals below retain their original scope.

`OrcaCore.Dag` SHALL be a separate package whose sole direct OrcaCore dependency is `OrcaCore`;
its workflow references remain public contracts. The post-gate
`admit-dag-authoring-friend-boundary` contract approves one authoring-only
`OrcaCore -> OrcaCore.Dag` internal friend for compiler-created build values, subject to an
exact compiled-type/member guard; it is compiled in the independently approved Task 8.2
checkpoint `a9f835f939d683500ca231c7ba491ab8eae2aaae` and is not a reverse package reference.
The independently approved `admit-dag-hosting-runtime-view` contract specifies only
`OrcaCore.Dag -> OrcaCore.Dag.Hosting` for three closed internal runtime-view types and
fifteen exact method/getter signatures. Its contract is independently approved at `43d869fc29e7daa3ec567d4602960f458eb98492` and canonical at independently approved checkpoint `a0da21ba9597e3864a3d4134120fbb0138417bd7`; compiled and independently source-approved at checkpoint `4eb2e8d3a68e0ae7d873bd4f54c53735beefb132`, with direct-child evidence `2fdfa59a747a5d1d1667abd63a8def88168a172b`; no public compiled
metadata, raw delegates, test friend, codec access or child authority is added to Dag.
The existing durable bridge decodes outputs before mapping and owns codec/commit/child work.
No OrcaCore package other than `OrcaCore.Dag.Hosting` SHALL depend on `OrcaCore.Dag`;
`OrcaCore.Dag.Hosting` is the approved outward DAG host adapter. Kubernetes,
AWS, job schedulers, and other external-work integrations SHALL live in outward companion/
integration application projects, which may remain
in the same solution. They own infrastructure SDKs, authentication/discovery, manifests,
watchers/reconcilers, and job DTOs. No Kubernetes/AWS/job-system type or SDK appears in an
  OrcaCore public signature or dependency closure, and the primary `OrcaCore` package excludes
them. A Kubernetes job gateway is an application integration, not an OrcaCore persistence or
transport provider.

The core exposes only provider-neutral identity and orchestration seams needed by such
applications: `StepOperationId`, normalized events with `EventId`, and opaque lease stop-proof
tokens. A new public provider/runtime SPI SHALL be added only after at least one concrete
integration demonstrates that it is provider-neutral; speculative job-specific SPIs are
non-conforming.

## 10.2 Provider ports (durable engine)

The durable persistence boundary SHALL be decomposed into focused ports; a reference provider
MAY compose them behind one logical transaction boundary:

### PR-010 Event store port
Append events with expected stream version (optimistic concurrency); load stream tail after a
version; load/save checkpoints. Version-conflict outcomes are first-class results, not
generic exceptions.

### PR-011 Inbox store port
Atomically accept or classify `WorkflowInboundEvent` by global `EventId` and normalized-envelope
fingerprint; retain direct/correlation records before a wait exists; persist stable definition-
fanout membership and per-target ownership; reserve/materialize compatible start-or-deliver intents;
and mark applied, duplicate, retryable failure, or poison outcomes. Accepted records have no
automatic TTL and SHALL NOT depend on source redelivery.

### PR-012 Outbox store port
Append outbound records in the commit boundary; claim/lease for dispatch; mark dispatched /
failed / poisoned; support backlog inspection (DU-031..033).

### PR-013 Projection store port
Update and query read models: instance summaries, active waits, accepted-event state, history,
typed successful outputs, DAG lineage, and trusted lease diagnostics — the backing for keyed
routing (EV-011), management queries (MG-002, DU-070), and reconciliation. Runtime keyed lookup
does not expose public instance enumeration or bulk retrieval.

### PR-014 Timer scheduler port
Schedule and cancel durable wake-ups that produce timer-fired commands after due time,
surviving restarts (EV-050).

### PR-015 Application and internal dispatch boundaries
`IWorkflowEventDispatcher` SHALL receive only materialized `WorkflowOutboundEvent` values and
return the closed success/retryable/permanent result. Internal continuation/provider dispatch uses
`IMessageDispatcher` and opaque provider records. Selector-aware claims and adapters SHALL make it
impossible for either record family to cross into the other dispatcher. Both dispatch paths SHALL
retain the observability and retry-delay strategy hooks required by DU-032.

### PR-016 Fixed payload codec contract
V1 payload serialization SHALL use the engine-owned, nonreplaceable System.Text.Json-based
codec identified as `orcacore-json-v1`. Registration validates supported type graphs and rejects
unsupported cyclic/polymorphic shapes; the same supported graph and authored order SHALL produce
the same bytes across hosts. Authors normalize unordered sets/maps. Providers store opaque
versioned payload envelopes and preserve exact bytes/format IDs; they do not choose codec,
resolver, naming policy, or polymorphism. Raw bytes never leak into application APIs, and no
serializer replacement hook is exposed by hosting.

### PR-017 Durable resource-governance store
`OrcaCore.Provider.Abstractions.ResourceGovernance.IDurableResourceGovernanceStore` SHALL expose `LoadLatestAsync` for current state, `LoadAsync` for explicit history,
and one expected-version atomic append for the `ResourceGovernancePartitionId` stream. The serialized
aggregate owns every pool, queue entry, atomic multi-pool reservation, ticket, review mark,
resize operation, stop-confirmation binding, and tombstone in that partition. Records carry
sequence, format ID, payload bytes, and checksum; append returns closed committed/conflict
outcomes. A provider that offers only per-workflow streams does not implement v1 durable leasing.
A latest read returns `ResourceGovernanceHead` for the requested partition from one committed
view. Version zero has no record; every positive version has one latest record of exactly that
sequence. A bad or missing record relative to the available head fails closed without fallback. PostgreSQL reads its
authoritative head and indexed latest record in one statement; in-memory reads the current
entry directly. Experimental SQL Server physically reads its retained state document. Returning
one record from that document does not bound its storage I/O by current snapshot size.
New SQL Server partition writes persist a version. Only absence of that property in a legacy
partition permits the retained record count as the available head; explicit null, non-integral,
negative or inconsistent versions fail. A legacy head with a coherently removed suffix can
look like a legitimately shorter history. A read never rewrites the legacy document.
The record factory validates positive sequence, supported format, checksum, and copied payload.
For explicit history inspection, the full-stream factory defensively copies and validates exact `1..Version` continuity with zero
version iff empty. Append accepts one copied non-empty batch numbered exactly after the expected
version and commits all or conflicts without partial persistence.

Scoped admission and queued promotion additionally require
`ICheckpointGuardedResourceGovernanceStore.AppendIfCurrentAsync`. The host supplies the
owner checkpoint versions it used to admit those occurrences. The provider checks every
version in the same transaction as the governance append. A changed or missing owner
checkpoint returns a conflict so the host can re-evaluate eligibility. Wrapped providers
forward this capability. An implementation without it cannot issue new scoped reservations.


### PR-018 Operational statistics store
`IWorkflowOperationalStore` SHALL refresh provider-owned stuck observations and return retained
operator statistics without exposing broad application enumeration or raw provider records.

### PR-019 Provider maintenance store
`IWorkflowProviderMaintenanceStore` SHALL apply provider-owned retention, archive, purge, and poison
maintenance under host/operator policy. It SHALL preserve atomic ownership and observability rules
and SHALL NOT create public application archive/purge commands.

## 10.3 Provider invariants (certification)

### PR-020 Atomic commit boundary
A provider SHALL commit, atomically or in a clearly defined transactional chain: appended
events, checkpoint update, inbox changes, outbox records, and projection updates (or
projection work scheduling) for one accepted mutation (DU-011).

### PR-021 Per-instance concurrency guarantee
Providers SHALL support the expected-version append (or equivalent) needed for CR-040/DU-022;
concurrent conflicting commits produce exactly one winner and a detectable conflict for the
loser.

### PR-022 Deletion/retention invariants
Provider retention/cleanup honors DU-051: never remove active instances, in-flight dispatch,
lease obligations, or required dedup/confirmation tombstones. Public archive/purge commands are
deferred and are not implied by this storage invariant.

### PR-023 Queryability invariant
Runtime metadata remains queryable per DU-070 regardless of how the provider stores business
payloads.

### PR-024 Provider certification suite
The product SHALL ship a reusable, provider-agnostic invariant test suite (the acceptance
criteria in document 12 marked provider-sensitive) that any adapter must pass — compatibility
and contract tests are part of the core test surface, not left to adapter authors. Certification
SHALL include scalar round-trip and exact ordinal/case-sensitive lookup for every persisted
strong matching value regardless of provider collation; provider-global start-key binding and
definition/version/structural-fingerprint/fixed-codec `PayloadFingerprint` conflict behavior;
serialized-definition/envelope size limits enforced before persistence; fixed-codec golden
vectors for `orcacore-json-v1`; and durable resource-governance aggregate conflicts/crash points,
atomic multi-pool FIFO grants, state-based reserved-unit accounting, pending reservation,
review-mark-retains-capacity, forced-stop quarantine, resize debt/no-new-grant behavior, exact
owner reconciliation/fencing, confirmation status matrix/tombstone retention, grant/cancel/
normal-release-confirmation races, and ticket/unit conservation.
Certification SHALL use only the four named friend post-commit lease barriers — workflow pending
obligation, governance reservation, workflow activation, and governance ownership confirmation —
with immutable partition/obligation/instance/generation/fiber/scope/token/ticket/pool/unit/provider-
generation facts. Each barrier blocks after commit and before the next protocol command so
restart behavior is deterministic without timing sleeps. It SHALL also cover `AmbiguousHeld`
retry retention, no overlapping in-process leased retry, host-loss same-identity retry, quarantine
before ambiguous progression, advanced diagnostics discovery, exact `ListAsync`, closed resize
`Applied`/`Conflict`, and latest-head, explicit whole-history and batch validation.
Runtime-created `StepOperationId` and `LeaseProtectionToken`, plus caller-created idempotent
`StopConfirmationId` and `ResourcePoolOperationId`, SHALL round-trip canonically without
cross-family substitution; exact operation/obligation identity survives reconstruction. The
caller-created values use their sole `Create(string)` factory, while runtime-created values use
their canonical parser/converter path; neither family exposes the other family's construction
members.
`DefinitionId`, `InstanceId`, `WaitId`, and `DagRunId` certification SHALL reject canonical
`Guid.Empty` text. Public/runtime failure serialization SHALL preserve the authoritative nonblank
stable `OrcaCoreException.Code`; CLR exception type names/messages are not protocol identity.

## 10.4 Ephemeral provider

### PR-030 In-memory baseline
The ephemeral engine's process-local store is the reference for shared wait matching and serialized
execution but makes no durable ingress acknowledgement promise. The in-memory durable provider SHALL
implement the complete current port contract, including pre-wait inbox retention, fanout/start
intents, public-event outbox dispatch, operational statistics, and maintenance, and SHALL run the
same provider certification as PostgreSQL and SQL Server.

## 10.5 Hosting integration (later phase)

### PR-040 Exact role-based host integration
Hosting SHALL expose exactly these reviewed entry points:

- `AddOrcaCoreEphemeralEngine(EphemeralEngineHostOptions)`;
- `AddOrcaCoreDurableEngine(DurableEngineHostOptions)`;
- callback-only `AddOrcaCoreDurableEventIngress()`;
- development/test-only `AddOrcaCoreInMemoryDurableProvider()`;
- production `AddOrcaCorePostgreSqlDurableProvider(PostgreSqlDurableProviderOptions)`;
- experimental `AddOrcaCoreSqlServerDurableProvider(SqlServerDurableProviderOptions)`; and
- `OrcaCore.Dag.Hosting.AddOrcaCoreDag(DagHostOptions)`.

Registration is idempotent only for the same role/options; conflicting duplicates fail startup.
`OrcaCore.Engine.Ephemeral` owns
`OrcaCore.Hosting.OrcaCoreEphemeralEngineServiceCollectionExtensions` and the ephemeral builder;
`OrcaCore.Durable.Hosting` owns
`OrcaCore.Hosting.OrcaCoreDurableEngineServiceCollectionExtensions`, the durable builder,
`IWorkflowEventIngress`, and `IWorkflowEventDispatcher`. Provider and DAG extensions remain in
their owning package-specific classes; no public extension class is split across assemblies.
Ephemeral and durable engine roles are mutually exclusive. Durable-engine and callback-only roles
own `IWorkflowEventIngress`; only the durable engine owns definitions/workers. The
`OrcaCore.Durable.Hosting` assembly owns the `IWorkflowEventDispatcher` port type, the application
registers its implementation, and the durable engine consumes it when an authored definition uses
`Publish`. Callback-only ingress persists events and hands off continuations but registers no
definition registry, worker, timer/reconciler, dispatcher implementation, or DAG coordinator. The
in-memory durable provider makes no restart claim; PostgreSQL and SQL Server each supply one
complete certified durable role. PostgreSQL is the v1 production storage target. SQL Server is experimental and has no qualified scale envelope. There is no catch-all registration, second hosted-service toggle,
implicit mode selection, serializer hook, binder facade, or application registration of individual
provider runtime-protocol ports.

The ephemeral assembly owns `EphemeralEngineHostOptions` and
`EphemeralTerminalRetentionPolicy`, both in `OrcaCore.Hosting` (MG-054 and doc 17 §17.4).
The optional policy is copied into the role fingerprint, including its null/enabled state and
all values. It adds no role entry point, provider SPI, friend, binder or serializer hook.
Ephemeral terminal retirement is host-local and independent of durable provider retention;
mandatory unaccepted-abort settlement cleanup applies even when that policy is omitted.

PR-041 adds one automatically owned ephemeral lifetime singleton to this same role,
not another role entry or option. Its types remain engine-owned in OrcaCore.Hosting;
the existing TerminalRetention fingerprint and provider boundary stay unchanged.

### PR-041 Ephemeral lifetime service and application disposal owner
OrcaCore.Engine.Ephemeral SHALL own exactly the seven doc-17 shutdown declarations
in OrcaCore.Hosting, including nested Completed/Incomplete, with internal construction
and the one StopAsync signature. The existing role SHALL reserve one singleton per
root, identical from child scopes; equal role/options remain idempotent. A conflicting
application descriptor before first registration SHALL fail ArgumentException for
services before mutation. No option, fingerprint value, role toggle, dependency,
serializer seam or friend SHALL be added. API/compile/package baselines change only
with implementing source, not this canonical transition.

One explicit application owner SHALL retain the actual host/provider/scopes/external
dependencies on Incomplete, reobserve, and dispose only after Completed and other
hosted stops. Ordered Generic Host drain SHALL register an application IHostedService
after the engine, stop sequentially (ServicesStopConcurrently=false), await its own
pending starts/handles using the shared HostOptions.ShutdownTimeout token, and keep
required ingress/dependencies alive. Concurrent stops promise no drain window. An
explicit host owner MAY instead await controlled starts/handles before engine stop,
without a concurrent host/engine stop. Plain DI SHALL first close its own submission
gate, join submitters/pending starts and drain handles while engine admission stays
Open, then call StopAsync. No plain-DI close-only API is introduced. Drain-budget
expiry SHALL proceed to stop; no incomplete outcome authorizes provider disposal.
RunAsync now surfaces incomplete hosted stop as an exception, possibly aggregated,
but still disposes in finally; that pattern SHALL NOT claim incomplete ownership
safety. Raw disposal only closes as abortive teardown and does not start a join,
veto external disposal or prove physical stop. [MG-066–069, NF-032]

## 10.6 Internal design conventions (extensibility-adjacent)

### PR-050 Explicit outcome primitives
Internally, the engine SHOULD use exactly three functional primitives — `Result<T>`
(expected success/failure at contract level: routing resolution, command decisions, commit
outcomes), `Option<T>` (present/absent lookups: checkpoints, waits, accepted-event records),
`Validation<T>` (accumulated authoring/build errors) — applied narrowly:

- public happy-path APIs MAY remain exception-based for ergonomics;
- no nesting like `Task<Result<Option<T>>>` without clear semantic need;
- `Validation<T>` only for build/config time, never runtime operational failures;
- no broader functional-abstraction stack.

Adoption order: builders (validation) → internal lookups (option) → command/routing/commit
paths (result).

### Durable DAG implementation status

Providers use the [run history reducer](../../src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunStateReducer.cs).
PostgreSQL and SQL Server share the [SQL run store](../../src/OrcaCore.Provider.Abstractions/Dag/Internal/DagRunSqlStore.cs).
See [qualification scope](12-acceptance-criteria.md#durable-dag-implementation-status).

<details>
<summary>Historical approval record — implementation status at the time of review</summary>

<!-- dag-run-contract-proposal:start -->
#### Approved durable DAG run contract; source pending (2026-10-05)

PR-010/012/015/020/021/024: explicit typed DAG branch and run lease/discovery/subscription operations on the real append port; IMessageDispatcher remains the internal dispatch port and excludes continue, workflow-event and all four DAG kinds. Every durable host installs the child pump; real storage certifies whole-run atomicity and complete first-create schemas, never compatibility ALTER or cross-stream atomic writes.

Full exact independently approved contract: [Task 1.1 RC-3](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-3-remediation-2026-10-05.md), with its exact API catalog. Earlier contract links below are rejected history. Approved RC-3 checkpoint e6802a3 / evidence 578593e; source pending. The four-block canonical transition is independently approved and checkpointed at 1770b2b, evidence 18bf865, activation 89e3b18. Source/provider slices remain independently reviewed and incomplete.

Rejected RC-1 predecessor (resolved lease parts retained by RC-3): Dag.Hosting owns admission/mapping coordination; Durable.Hosting owns bridge-only lease access and role-free committed child-join/cancel coordination. Provider FIFO grants one bounded mutation turn (5s lease, 15s absolute cap), then release before idle/child/capacity waits. New arrivals cannot starve prior joins/cancellation. Expired boot-host observer hints have bounded cleanup; compact changed-node events retain one current full checkpoint, not a full snapshot per event. The earlier linked contract is the rejected predecessor; the superseded rejected contract/API catalog was [RC-1 remediation](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-1-remediation-2026-10-04.md). No source, canonical sync or new friend is claimed.

Rejected RC-2 refinement (2026-10-05; superseded by RC-3 below): read/decode/evaluate/normalize immutable inputs outside all lease turns; retain one physical evaluation per node/host and completed receipts across unrelated version conflicts/capacity deferral. Short commit turns only recheck and append. No mapper time budget or expiry failure exists. Exact operational pressure/gauges, provider production/test clocks, same-host FIFO outcomes, explicit captured host-limit parameter, reachable DAG-role cancellation and StartAuthorized-only persisted state were in the rejected RC-2 successor. DG-P19–21 require real-storage evidence before source approval.
RC-3 approved contract (2026-10-05; source pending): MaxConcurrentNodes remains ONLY the PER-RUN child/start-intent ceiling, never a host-global mapper pool. The distinct internal DagEvaluationParallelismPerRun=1 uses dedicated isolated run lanes and fair round-robin dispatch; a stuck mapper retains its own lane, not another run's permit. Evaluate only the lowest Ready ordinal in the free child window, zero look-ahead, one evaluation OR receipt/run/host; successful admission rechecks authored order under the fence, never mapper-completion order. Cross-host evaluation duplicates are allowed one/run/boot host. A newly Ready lower node invalidates a higher speculative receipt to avoid single-host order deadlock; capacity/time/unrelated versions do not. Non-success joins transitively block descendants. Ready hints ack bounded local wake acceptance before mapping and continuous wrapping discovery recovers acked/lost/poisoned hints. DG-P22–24 require real-storage ordering, isolation and wake/death evidence later, not current acceptance credit. Docs 08 CP-025/027, doc 12 AC-609/611/617 and doc 17's distinct-limit taxonomy keep their existing obligations. No mapper exactly-once promise, new option or friend is introduced. The four reviewed blocks are canonical at 1770b2b; this first uncommitted source slice implements typed stream identity only, not run persistence, mapping, pumps or the durable bridge.

Transition addendum: [1.3/1.4 P3 dispositions](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-3-1-4-rc-3-transition-addendum-2026-10-05.md). Mapping may be evaluated once per run/boot host on competing hosts and after the named precommit invalidation; no exactly-once mapper invocation is promised.

<!-- dag-run-contract-proposal:end -->

</details>

## Native publishing assessment (approved 2026-10-21)

The independently approved issue #3 assessment (NF-033, AC-555–562; 7639189 /
verdict baae5ad) uses the existing three-package ephemeral closure and named DI
steps. Both native JIT controls pass; trimmed/AOT defaults and reflection-enabled
extras are unsupported for that exact profile. It adds no provider, role,
fingerprint, friend, codec resolver or serializer hook. PR-016 and PR-041 remain
unchanged; any compatibility remediation needs its own reviewed amendment.

## PR-016 native metadata amendment (issue #13; source-qualified, release pending)

The fixed engine-owned orcacore-json-v1 wire contract remains authoritative.
The metadata entry point is OrcaCore.WorkflowJsonMetadata.Register<TContext>()
where TContext : System.Text.Json.Serialization.JsonSerializerContext, new().
It selects one process-wide ordinary source-generated metadata context, with no
new role option/fingerprint, dependency, friend, provider hook, options/resolver
parameter or application converter. No provider/scope is captured or disposed.
Context configuration/provenance is validated; a baked string-enum context and
a handwritten renamed-property resolver reject with NotSupportedException before
publication, retain retry and cannot be accepted merely because options look
default. Same-type successful registration is idempotent without reconstruction.

PR-016's existing wire semantics and unsupported shapes are preserved. Generated
mode on .NET 10 adds exactly one declared-shape admission exception: reject a
reachable member whose AssociatedParameter.IsMemberInitializer is true and whose
JsonIgnore condition exists and is not Never. Reject before effects for omitted
and present values; use SFE-TYPE-002, not the missing-metadata SFE-TYPE-003.
No model construction/getter/sample deserialization may classify it. Unused
excluded context roots do not invalidate registration. Positional records with
no omission policy and genuine constructor-bound/mutable controls remain eligible.
Both modes check each submitted representation for byte-stable reconstruction. A
conditionally omitted value that reconstructs with different bytes is rejected,
including under legacy JIT. The context never enters a fingerprint.
The selected three-package closure gains no durable/DAG/provider support claim.
[NF-034, AC-563–574]

The approved 2026-10-25 catalogue also exposes only the existing sealed OrcaCore.Abstractions.Ids.StrongStringValueJsonConverterFactory, its implicit parameterless constructor and two overrides. The eleven-type table/body and strong-value attributes remain unchanged. Ordinary generated DTO attribution is allowed; explicit context converter settings, even for this factory, still reject before publication with valid retry. No provider ownership or codec replacement is introduced.

## PR-042 Issue #16 contract ownership (implementation pending)

PackageId/assembly and namespace OrcaCore own exactly the nullable runtime-created
WorkflowFailure.ExceptionType getter and the nonvirtual base
WorkflowInstanceHandle.WaitForSettlementAsync(CancellationToken = default) method.
No public constructor, setter, helper, overload, option, exception class, provider
port, package, dependency or friend is added. The existing operational wrapper
uses inherited InnerException, ephemeral only. Durable settlement rejects locally
without provider access. Durable engine-produced failure fields stay null-type;
fiber/checkpoint/outbox/projection/provider stored failure bytes must match base
0a8e375 in InMemory and provider certification. Shared typed application values
can use the exact legacy/v2 reader without changing durable error production.
The normative companion changes in task 2.1; executable assembly/compile/package
baselines change only with task 3 source. Contract text is not an installed API.

## Runtime correctness provider qualification

### PR-024a Position-fact and checkpoint-lineage certification
Every retained durable provider SHALL certify the additive workflow position event, atomic expected-version fencing of position-only yield and fiber-failure commits, and checkpoint parent/root lineage on insert, replacement and clearing. Tests SHALL use two independently constructed stores/runtimes against the same database/schema for checkpoint/tail and post-tail publication races. Full provider suites supplement these cases; a single store object or in-memory success alone is insufficient evidence. PostgreSQL qualification includes the reviewed lineage columns/read/upsert change. SQL Server correctness alone does not qualify its storage operating envelope, governance history scaling or support promotion. Fresh-store tests do not certify migration of an already-journaled initial schema.

### PR-012a First usable addressed DAG wake

For each run, boot recipient and subscription, the outbox SHALL retain at most one live
provider-generated addressed ready notice. An append SHALL use the cursor and expiry of the
accepted registration. A behind-head renewal returns `AlreadyChanged` without changing them.
If the live notice's version exceeds that cursor, the append preserves its payload, state,
identity, dispatch attempt and lease. Otherwise it replaces the obsolete live notice under the
same ID and fences late acknowledgement, release and poison. With no live notice, the append
creates a fresh one. The notice wakes the exact recipient to read the latest committed checkpoint.

This rule supersedes the per-append addressed notice and per-version deduplication rule in
[RC-3 section 6](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-3-remediation-2026-10-05.md).
Caller-supplied writes, unaddressed progression, child work and settled or poisoned evidence keep
their separate ownership. An identity collision rolls back the entire append. The
[provider requirement](../../openspec/specs/durable-persistence-and-outbox/spec.md#requirement-addressed-dag-observers-retain-their-first-usable-wake)
defines both commit orders and applies to InMemory, PostgreSQL and SQL Server.

### DAG observer admission

Each run admits up to 64 live subscriptions across host boots. Providers serialize admission with the
committed head and effective run clock. A matching live renewal can proceed at capacity. An expired
registration competes for a slot. A behind-head request returns the current head. At-head saturation
returns `CapacityExceeded` and preserves existing registrations and notices.

Ordinary relational mutations read live registrations and any exact identity they must verify.
Maintenance scans bounded pages past protected poison and active claims, then rechecks expiry and
ownership before removing eligible rows. Expired registrations occupy no live slots.
[Provider admission requirement](../../openspec/specs/durable-persistence-and-outbox/spec.md#requirement-dag-observer-admission-is-bounded-per-run)

## Execution authority and provider transactions (DU-022/060, DR-035/038)

Use a fresh schema with a protocol version, digest validation and indexed expiry discovery.
Reject incompatible workers before admission, including callback-only and maintenance
writers. Run PostgreSQL and experimental SQL Server proof schedules separately. InMemory
serializes only within a shared development store. Restore requires writer isolation and
a new store incarnation. No live upgrade or mixed protocol is supported.

Each transaction SHALL acquire the applicable keys in this order.

1. Shared route, start binding and fanout keys in canonical order.
2. All affected instance authorities sorted by stream key.
3. Workflow records in key order.
4. Governance partition and then exact claim and receipt records.

Discover affected keys before acquiring mutation locks. Release and restart if any earlier
key, partition revision, ticket generation, membership or affected FIFO prefix changes.
Apply this order to release, renewal, promotion, resize, reconciliation and management.
Condition every workflow decision in the transaction making it durable. A preliminary
read or separate session cannot authorize the write. Release no capacity by elapsed time.

Timers, continuations and outbox records SHALL use distinct unexpired claim attempts for
disposition. Reject advanced unfenced scheduling, claim, completion and release on the new
schema, including ITimerScheduler.ScheduleAsync upserts that clear claims. Never infer the
latest handle from TimerId. Interrupted drains release unfinished attempts conditionally
or leave each discoverable after bounded expiry. A busy signal cannot retire the last wake.

### PR-080 Catalog and capability transactions

All Durable providers SHALL implement DU-080/081. Reject unfiltered claims for version-dependent work and providers lacking mandatory catalog support. Serialize compare/install, route revisions and empty membership predicates under ordered shared keys before sorted instance authority, workflow state, governance and claim receipts. Restart from a fresh observation on drift or discovery of an earlier key. No application code under these locks. Limit and rank after compatibility filtering and preserve fair progress across eligible instances. Protect exact dispatch receipts through reclaim.

Persist one immutable inbound envelope with a frozen membership decision and independent recipient rows. Event identity, optional reply slot, recipient reservations and handoff commit together. Each selected recipient's match, timer discharge, resume proof and progress SHALL commit with its authoritative transition. Preserve deduplication through cleanup. Retryable admission pressure leaves no partial commit. Certify InMemory, PostgreSQL and SQL Server at their existing support tiers.

Treat the combined format as a coordinated pre-release cutover. Drain, fence old writers and provision fresh storage unless a separately verified migration preserves every original binding and obligation. Never guess missing proofs from a replacement deployment. Retain compatible readers for required historical reads. After new acceptance roll forward or migrate verified data, never reopen the new store with incompatible binaries.

### PR-081 Single-delivery repair and retention

Use the authoritative inbox or external workflow-event outbox and a provider-indexed failure view. Redrive SHALL compare one open poisoned episode, authority, revision, generation and absence of active claims at commit. Validate the original bytes, schema and binding proofs without invoking author code under lock. Follow PR-080 lock order. Fence stale writes and releases from earlier generations. Commit the episode disposition, new generation, original ordering key, capacity reservation where required, pending eligibility, durable wake where required, audit and command receipt together. Preserve earlier dispositions. Failed eligibility leaves the episode open.

For inbox repair require the same live instance and its original active subscription or the exact original still-active exclusive wait. Require the exact owner fence, available capacity, no prior consumption and current cancellation, terminal, deadline and route checks. Persist this restriction through restart and recheck at match. A lost destination becomes Undeliverable. Never create a new start, replace a recipient or select a later exclusive wait for the same key. For dispatch require the original committed publication, destination, contract, EventId and exact dispatch authority. Publisher completion alone does not block dispatch. If an external send may have occurred require evidence of downstream idempotency or reconciliation proving safe resend.

Protect every unresolved delivery, open failure, live claim, redrive and shared reference from cleanup. Resolution can remove only that episode's maintenance blocker. Reclaim payloads only under existing operator retention and reference policy. Preserve deduplication, original disposition, command receipts and required audit evidence. Provide equivalent transactions on InMemory, PostgreSQL and SQL Server at current support tiers. Require the PR-080 writer fence and verified cutover. Never invent historical proofs.

Resolve an unbound reply or start delivery under maintenance authority by exact route, delivery and applicable intent revisions serialized against binding and cleanup. Reject stale observations. Terminal resolution uses the stored terminal revision. Neither requires a fabricated instance grant. Reject generation-blind writes, including failure and release by EventId or status alone.

If a pending redrive loses its pinned exclusive wait or live subscription, the winning transition SHALL retire it or commit bounded recoverable cleanup even if no next wait occurs. Terminalization follows the same rule. Release outstanding capacity once. Open exactly one closure-only Undeliverable episode or restrict an existing open poison episode to closure without erasing earlier evidence. Never reopen a settled episode. An individual shared wait timing out leaves the subscription and its pending copies intact.

Pin transport mapping and resend proof on a redrive. Filter before claim and revalidate the exact destination and still-effective safety evidence at every reclaim and immediately before every resend. Use the verified immutable adapter binding. Local absence defers. A proven destination change or expired proof blocks the send with observable poison. Require downstream deduplication covering outstanding or delayed sends, or proof of no prior effect with all prior senders fenced or quiescent. A negative lookup or lease expiry alone cannot prove this.

## Protected disposition provider protocol

### PR-082 Fenced evidence and purpose-specific receipts

Adopt a new incompatible Durable writer protocol and fresh store format. Version the workflow envelope, manifest evidence policy, provider authority, indexed wakes and governance receipt representation together. Reject unknown formats, missing required fields and incompatible writers before mutation, including maintenance, callback, management and restore tools. Protocol support and an integration's business capability are separate. A compatible control-only worker may reconcile persisted facts without invoking an adapter or author code.

Preserve the existing transaction lock order, conditional checks and provider-time floor under exclusion. Validate all affected authorities, current control and grant revision, expected workflow version, intent, membership, ticket generations, aggregate revision and affected FIFO prefix in the transaction that changes governance. Rediscover and restart on drift. Never hold locks across integration I/O. Each accepted governance operation atomically records its effect and immutable evidence keyed by the exact intent, purpose and DU-084 coordinates. Distinguish queued withdrawal, pre-activation compensation, ordinary close and confirmed quarantine release. Idempotent reconciliation reads the original evidence. A conflicting binding cannot mutate or authorize publication. Preserve an already promoted successor.

For confirmation, apply MG-064 under exclusion to the trusted request, exact detached token and original ticket group. Only the governance commit accepting that request SHALL bind the winning confirmation ID, release all original tickets, record the receipt and leave a durable reconciliation wake even for a terminal workflow. A candidate that conflicts, is rejected or never commits cannot reserve an ID or prevent a later eligible request with a fresh ID. Recovery follows the recorded winner only, finishing the workflow tombstone and dependent wakes idempotently under current cleanup authority without reopening the workflow. Apply MG-064 to caller retries, including AlreadyConfirmed and ConfirmationConflict.

Where governance must mutate, workflow intent, governance action and workflow publication are distinct recoverable commits. A quarantine transfer without ticket release may share the workflow publication commit. Permit narrowly fenced duty revisions and wake changes under a pending final election without permitting a new winner, clearing its control or exposing the result. Atomically advance the exact workflow position and authorized consumer facts only after valid disposition. Preserve independent sibling updates on rebase. No aggregate count or stale read substitutes for proof.

Drain and reconcile the old cohort, exclude all writers and preserve a tested backup before cutover. Start on a fresh supported store. No mixed versions, automatic reinterpretation or live downgrade. Before new admissions rollback may reactivate only the isolated predecessor. After admission use compatible forward recovery or an isolated compatible restore with post-backup effects reconciled. Rotate the store incarnation with old writers excluded. Preserve original proof coordinates, monotonic history and outstanding capacity. Discharge an inherited duty only from the reconciled restored history, checking its original coordinates, or from a newly authorized exact action there. Reject late evidence from the old store even for an identical intent. Require the current incarnation and fresh authority for all mutations. Block admission if post-backup activity, effects or capacity remain unaccounted for. Re-establish recovery wakes under fresh authority. Never rebind an old receipt to another dispatch, remint proof or replay an inherited effect on missing evidence. Keep unverifiable actions blocked. PostgreSQL and experimental SQL Server require separate real-store certification. InMemory covers one shared development store.

### PR-083 Isolated repair of a retained DAG projection

The provider SHALL support explicit read-only verification followed by a separately invoked offline rebuild of checkpoint payload and derived node rows only. Verification SHALL distinguish a matching projection, a reconstructible mismatch, unverifiable history and conflicting operational evidence. Apply SHALL require independently trusted head evidence, intact operational state, a protected backup, writer exclusion and no live turn. Under exclusion, revalidate the exact target and pinned evidence and atomically replace the permitted materialization or change nothing. Respect existing time bounds, uniqueness and isolation. A retry at an already verified identical target SHALL be a no-op. A changed plan or lost evidence SHALL require fresh verification.

Preserve stream identity, version, expected digest, clocks, start bindings, operations, ownership, queue, delivery, observer, child and resource evidence. Never manufacture evidence, append a run record or replay dispatches during repair. Only the normal fenced paths MAY resume applicable duties afterward. Repairs are an internal provider maintenance responsibility. Relational maintenance SHALL be usable outside test runners. InMemory qualifies within its live store lifetime only, through an in-process provider-owned development harness. Require an independently retained immutable image captured before damage for the same isolated store. Without it refuse repair. Replace the snapshot node collection and checkpoint atomically under the store gate while preserving other snapshot fields, the retained records and operational data.

### PR-084 Bounded continuation claims

PostgreSQL, SQL Server and InMemory SHALL accept internal grouped limits only on explicitly supported, worker-scoped, continue-only claims. Use the resolved store. Preserve public port signatures, other selectors, old requests, durable formats and existing service tiers. Under one atomic provider boundary, verify incarnation and required capabilities, bindings, partition, role, destination, due time, state, lease expiry and live continuation exclusion before ranking and limiting. Use provider time. Preserve independent repair. Use the persisted workflow stream instance as the live-claim exclusion key. Require a matching, present worker instance target for each grouped member. Reject any mismatch before ranking and retain diagnostic evidence. A legally untagged row SHALL receive fair singleton service only with authoritative compatibility proof and trusted stream coordinates carried to payload validation. Exclude all other rows for its stream in that read. Never add it as a duplicate. Preserve independent binding repair and require verified migration for otherwise unprovable work.

Give up to r distinct available keys their first eligible records before extras. Order by oldest eligible worker turn with a stable record tie break. Add up to e extra rows in successive rounds for those selected keys only, up to K per key and the requested row bound overall. Keep skipped peers eligible, rotate claimed rows behind prior waiting peers and ensure eventual eligible progress around locked prefixes. Publish leases and incremented attempts together or none. Preserve each conditional disposition under the original fence. Competing continuation workers SHALL NOT acquire a key with a live continuation lease, including after partial settlement. Before overlap or rollback, verify PR-080 compatibility and common exclusion across readers, writers and wrappers for existing and future records. Where old workers rely on nullable targets, restrict overlap to verified matching tagged records. Otherwise drain and fence incompatible participants or migrate with verified preservation of obligations. No lock spans user execution.

Without explicit support, reserve no extras and never request more rows than reserved workers. Reserve one worker per possible row for reading and preparation. Before dispatch keep only one valid head per key, conditionally release all duplicates and return all surplus reservations. Transfer one worker to each surviving head through cleanup. No wrapper bypass, speculative widening or implicit retry. Preserve ordinary requests and normal lease expiry for unresolved claims.

### PR-085 Typed continuation settings

The existing Durable engine registration SHALL validate, copy and compare all four declared continuation limits from document 17 before mutating the service collection. Repeated equivalent registration SHALL be idempotent. Reject conflicting duplicates, including differences masked by a smaller active limit. Host-local scheduling choices SHALL NOT affect worker compatibility, workflow fingerprints, persisted contract versions or other hosts.

### PR-086 Host operating policy is an additive registration contract

The Durable hosting package SHALL own the typed worker policy defined in document 17 §17.4. Existing valid registrations and callback-only ingress SHALL remain usable. Tighten rejection of conflicting duplicate registrations to include the event failure limit. Keep one frozen source per worker and validate its hosted projection before work. Publish XML remarks, ranges, cross-setting behavior, tuning and restart guidance and a compiling public example. No provider API extension, package dependency or schema migration is required.

### PR-087 Work claims preserve each lane's duration and batch

Use the outbox settings for lifecycle, workflow-event and hosted DAG child and ready requests, the continuation settings for ordinary continuation requests and the timer settings for fenced timer requests. PostgreSQL, SQL Server and InMemory SHALL preserve their authoritative clock, precision, selectors, capability checks, fencing and attempt-specific conditional settlement. Apply a new duration only to new claims. Abandoned attempts SHALL recover under their recorded expiry. Preserve direct requests, legacy overload defaults and all stricter worker and grouping limits. Never substitute a claim lease for resource review, execution authority, protected evidence, run turns or observer leases.

## Independent workflow storage and conversion

### PR-088 Independent workflow storage

PostgreSQL and experimental SQL Server SHALL permit an independent ordinary workflow start or append to commit while a writer with disjoint business keys is held. They SHALL avoid a shared workflow write lock, missing-key range serialization across unrelated starts and transfer or reconstruction of unrelated histories. Protect all applicable shared keys and predicates, then affected authorities, workflow records, governance and claim receipts in the existing order. Restart on dependency drift. Preserve catalog identity, aggregate-kind exclusion, original binding bytes, version, incarnation, owner and control checks, database time, atomic business effects and all required recovery evidence. Keep legitimate contention on the same key. Use shared store identity pins and common ordered per-key reservations for catalog and wait installation. All providers SHALL provide a consistent committed detached view for all pool inquiries, keep pure observations free of persistent state changes and preserve their documented ownership boundaries.

### PR-089 Indexed work and recovery

Server providers SHALL select from indexed metadata before loading the required payloads. Retain PR-080 through PR-087 including fair heads before extras, stream-wide continuation exclusion, independent lanes, exact authorized attempts and generations, durable wakes and retained failures. All selectors capable of returning continuations SHALL coordinate live exclusion before skipping locks and revalidate head and time after waits. A selective claim SHALL NOT require unrelated workflow histories or place ordinary appenders behind a shared selector lock. Keep atomic cross-record decisions, maintenance exclusions and prescribed separate commits. Detached reads SHALL represent the applicable committed view.

### PR-090 Offline format replacement

An incompatible SQL Server workflow format SHALL be installed into a fresh isolated schema with the complete verified first-create journal and no mixed writers or automatic upgrade. Before activating converted data, prove writer exclusion, a restorable backup, exact source compatibility, complete import, independent reconciliation and fresh authority. Preserve original coordinates, bindings, ordered facts, sequence boundaries, obligations, evidence and capacity. Reject uncertain activation and stale participants. Before new acceptance or effects, use only a verified isolated predecessor under restore rules. Afterward, use forward recovery or a reconciled restore covering all subsequent effects. Require an atomically published activation proof on every path. Reject raw shape or identity drift, loss of sequence high-water marks, or divergence from trusted independent DAG heads, replay and duties. Rebuild fresh authority under a monotonic time floor and fence inherited capabilities even without embedded store identity. Preserve PR-082 restore and PR-084 settlement obligations. A new empty store does not demonstrate conversion.

### PR-091 Durable terminal snapshot wait

`WorkflowInstanceHandle` SHALL expose the public nonvirtual member specified in document 17. Resultful handles inherit it. Durable handles support it on initial start, replay and reopening under the existing binding rules, with or without output. A pre-cancelled token SHALL cause cancellation with that token before mode dispatch, subscription or reading. With a live token an Ephemeral handle SHALL reject this wait with `NotSupportedException` even after retirement. Durable handles retain the existing rejection of `WaitForSettlementAsync`. Keep output, Ephemeral settlement and DAG notification contracts unchanged. All Durable providers SHALL support MG-085 without requiring local execution or peer notifications.

### PR-092 Confirmation receipt and pending repair

InMemory, PostgreSQL and SQL Server SHALL atomically persist the winning confirmation identity, disposition evidence, exact ticket release, eligible promotions and independently discoverable repair duty. Retain the evidence and duty until the matching owner-fenced workflow commit records the winning ID and clears only its token. Keep accepted evidence through the normal retention window. A volatile store guarantees recovery while its backing state survives. Both databases SHALL support discovery by another eligible host after process loss without caller replay. No new persistent representation or schema is required.

### PR-093 Outbox settlement destinations

For every record kind, `IWorkflowOutboxStore.MarkAsync` SHALL accept only Dispatched, Retryable or Poisoned as requested outcomes. A live authorized claim presented with any other value SHALL return false and remain usable without mutation. Requested outcome validity SHALL NOT replace a positive current attempt, existing applicable authority checks, post-lock expiry checks or required publication entry proof. Otherwise eligible direct generation-zero calls SHALL remain valid without an ambient worker grant. Check the incarnation of any supplied grant. Redrive SHALL require the current attempt and a matching incarnation, destination and writer grant. An earlier generation's attempt SHALL NOT settle the current generation. Preserve cancellation and stale-authority precedence, permanent retirement on observed expiry, retry limits, poison detail, separate conditional release and materialization handling.

A provider SHALL preserve records containing undefined historical states, support read-only identification and withhold automatic dispatch, settlement or repair based on those values. Preserve associated evidence for explicit reconciliation. A defined state that is invalid as a request remains a legitimate stored state.

When an undefined instance outbox state is the deciding blocker, inspection SHALL report PendingOutboxDispatch and provider archive and purge SHALL atomically recheck and return Rejected with that blocker without reclassifying or deleting evidence. Preserve earlier blockers. Decoding errors SHALL prevent destructive changes.

An unknown addressed DAG notice SHALL protect its entire run, subscription and recipient coordinate from deletion on unsubscribe and expiry pruning. Allow logical expiry without renewal, live capacity use or removal credit. This is a protected-evidence exception to physical pruning only. Bounded maintenance SHALL continue for unrelated eligible coordinates and resume for the affected coordinate once reconciled.

## Ordinary execution resources

A capable provider must bind an admission decision to incarnation, partition, key, owner, occurrence and dispatch. Reserve discovered keys before authority, revalidate before mutation, sample store time under exclusion and signal only after commit. Unknown commits require resolution. Never admit through a fallback scope.
