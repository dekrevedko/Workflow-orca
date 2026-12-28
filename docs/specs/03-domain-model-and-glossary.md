# 3. Domain Model and Glossary

This document fixes the canonical vocabulary and the conceptual model. All other documents
use these terms with exactly these meanings.

## 3.1 The first-release product axis

The first release has one definition semantic kind, **workflow**, and two explicit execution
modes:

| Execution mode | What it changes |
|------|-----------------|
| `ephemeral` | In-process execution with no restart-survival claim |
| `durable` | Persisted execution, restart-safe waits/timers, rehydration, retention, and version binding |

Mode changes guarantees, not the meaning of shared workflow structure. Durable-only features
must be absent from ephemeral-facing APIs where practical (compile-time separation preferred)
and rejected before execution otherwise. Saga/compensation is a separate future semantic kind,
documented in [document 07](07-requirements-saga.md), and is not a first-release axis or public
surface.

## 3.2 Glossary

### Definitions and authoring

- **Workflow definition** — immutable, versioned, authored description of control flow and
  business steps. Produced by a fluent builder; validated at build time.
- **Typed workflow contract** — an immutable definition contract with one declared input type
  and, for resultful workflows, one declared successful-output type. Reusable typed workflow
  references carry those types; resultless workflows use a one-arity definition/reference
  rather than a phantom output. Starting and DAG composition infer the contract rather than
  accepting untyped payload bags.
- **Definition identity** — validated immutable reference values `DefinitionId` +
  `DefinitionVersion`. `DefinitionId` is factory-created with canonical parse/round-trip;
  `DefinitionId.New()` never returns `Guid.Empty`, parsing its canonical text is invalid, and
  `TryParse` returns false/null for it. `DefinitionVersion` rejects non-positive values and
  provides an explicit initial value.
  Instances bind to both, so language `default(struct)` cannot bypass their invariants.
- **Compiled plan** - the immutable, validated instruction/scope graph produced by the
  `DefinitionCompiler`. Engines execute this plan; they do not rediscover control flow from
  builder objects at runtime.
- **Plan fingerprint** - the canonical hash over compiler format and authored structure:
  node/member kinds and order, validated strong values, referenced step/workflow types, static
  request values, and the fixed codec format. It deliberately excludes delegate IL, selector/
  projector/merge bodies, DI configuration, mapping logic, and external-request construction.
  Changing excluded opaque behavior requires a new `DefinitionVersion`; the version bump is the
  sole v1 detection contract for that change.
- **Fiber** - one linear instruction position with private branch state, lifecycle phase,
  ownership, and scheduling metadata. A fiber is cooperative work, not an operating-system
  thread and not an independently addressable workflow instance.
- **Execution scope** - the runtime-owned parent/child boundary created by root `Parallel`,
  root `ForEach`, or scoped durable resource acquisition. It owns child fibers, blocked obligations,
  committed results, cancellation, join state, and exactly one parent continuation.
- **Quantum** - one bounded runtime-owned turn of a runnable fiber. It ends after one user-step
  invocation, suspension, branch return, failure, or the internal-instruction/time limit.
- **Branch return** - the single reachable terminal instruction of a branch fiber. It
  serializes one typed result for its owning scope; it does not end the workflow.
- **Merge** - the pure synchronous function evaluated at a scope join over a read-only parent
  snapshot and canonical committed result input. It returns the complete replacement parent
  state, may be reevaluated before a winning append, and contributes to exactly one committed
  scope join.
- **Step** — unit of workflow structure. Two families:
  - *Infrastructure (control-flow) steps*: `Init`, `End`, `If`, root `While`, root `Parallel`
    joined by `WhenAll` or `WhenAllOutcomes`, `Wait`, `Delay`/`Timer`, bounded root `ForEach`,
    durable root `ContinueAsNew`, ephemeral transient-pool scopes, and durable scoped
    `AcquireResources`, plus durable workflow-authored `Publish`. Workflow-authored `Cancel` is deferred.
  - *Business steps*: user-defined async units implementing the step contract.
- **Step contract** — a business step receives a typed execution context (business state,
  resumed-event access, execution identity, and cancellation token) and returns a **step
  result** expressing completion, failure, or a dynamically selected event wait. Structural
  authoring owns ordinary waits, branching, joins, timers, leasing, and other orchestration;
  `StepResult.WaitForEvent` exists only when the event/correlation is known after the business
  step runs. Every invocation receives a fixed-codec-detached attempt-local state copy. Mutable
  state may be changed through `StepContext<TState>.State`; immutable/value state is replaced
  through `ReplaceState`. Step results never carry business-state changes, and only a winning
  successful attempt may commit its detached state.
- **Step operation** — one logical visit to one business step. Its runtime-created opaque
  `StepOperationId` remains stable across retries, timeout handling, crash recovery, replay,
  and competing durable hosts. A new loop visit, parallel branch occurrence, `ForEach` item,
  or continue-as-new generation receives a new operation ID. `AttemptNumber` identifies the
  durable retry-policy ordinal and is diagnostic only: physical redispatch after host loss reuses
  it, and only a committed eligible failure/timeout retry transition advances it. It is never an
  external-effect idempotency key.
- **Decorator / policy** — a behavior modifier attached to the immediately preceding eligible
  business step.
  V1 exposes `WithRetry(maxAttempts, fixedDelay?)`, `WithStepTimeout(timeout)`, and the
  ephemeral-only transient-pool guard. Retry counts the initial attempt and has only an optional
  fixed delay. Duplicate or misplaced decorators fail authoring. A persisted durable resource
  acquisition and whole-workflow `CompleteWithin` are structural, not step decorators.
- **Public runtime failure** — every public runtime exception derives from `OrcaCoreException`
  and exposes one nonblank stable `Code`. Built-in classes bind fixed codes; normalized arbitrary
  author/integration exceptions use the documented generic code. CLR type names and messages are
  diagnostics, not protocol identity.

### Named matching values

A text value that must match across authoring and configuration, two application call sites,
two hosts, or application and provider boundaries SHALL be represented by a named immutable
type rather than a raw `string`. The initial family is `EventName`, `WorkflowOutcomeName`,
`AuthoredBranchId`, `DagNodeId`, `ResourcePoolName`, `TransientPoolName`,
`StartIdempotencyKey`, `InstanceId`, `CorrelationId`, `EventId`, `WaitId`, `AuthoredLocation`,
`DefinitionFingerprint`, `PayloadFingerprint`, `StepOperationId`, `LeaseProtectionToken`,
`StopConfirmationId`, `ResourcePoolOperationId`, and `ResourceGovernancePartitionId`.

Each named type has one validating construction family, exposes its scalar value read-only, and
has no implicit conversion from or to `string`. Caller-created string-backed values --
`EventName`, `WorkflowOutcomeName`, `AuthoredBranchId`, `DagNodeId`, `ResourcePoolName`,
`TransientPoolName`, `StartIdempotencyKey`, `CorrelationId`, `EventId`, `StopConfirmationId`,
`ResourcePoolOperationId`, and `ResourceGovernancePartitionId` -- have private constructors and
one public `Create(string)` factory. They expose no public constructor, `New`, `Parse`/`TryParse`,
raw-string overload, or construction alias. Runtime-created identities instead expose their
approved canonical `Parse`/`TryParse` paths; `DefinitionId` retains `New` plus parsing, and
`DefinitionVersion` retains its validating integer constructor and `Initial` value.
`InstanceId`, `WaitId`, and `DagRunId` reject the canonical `Guid.Empty` text through the same
throw/false-null parser rule as `DefinitionId`.

String-backed construction rejects null, empty, all-whitespace, and leading/trailing-whitespace
values rather than trimming or otherwise normalizing them.
Equality, hashing, routing, persistence, and provider lookup use exact ordinal case-sensitive
semantics. JSON and protocol converters encode the value as one scalar string. Every provider
SHALL preserve the same equality and any limit explicitly specified for that type; a provider
SHALL NOT introduce a smaller value space and provider-default collation MUST NOT change the
contract. `default`/null is rejected again at every public and advanced seam because language
defaults can bypass construction.

`AuthoredBranchId` identifies a branch in the authored graph. It is distinct from any internal
composite branch address, `FiberId`, `ScopeId`, or scope-entry occurrence. `WorkflowOutcomeName`
is optional fixed metadata authored on a successful root completion; runtime state does not
select among dynamic outcome names. Dynamic classification belongs in the typed workflow
output. Unnamed completion is represented by absence, not an empty/default name.

### Instances and state

- **Workflow instance** — one logical execution of a definition. Identified by a globally
  unique, stable **`InstanceId`** that is independent of process, thread, memory object, or
  activation. Optional identity extensions: `StartIdempotencyKey` (caller-selected
  start-deduplication identity, distinct from `InstanceId`; durable bindings survive restart,
  while ephemeral bindings expire with atomic retirement under MG-058),
  `ParentInstanceId` and `RootInstanceId` (child-workflow lineage), and a monotonic
  **execution epoch / stream version** for concurrency control.
- **Runtime state** — engine-owned orchestration metadata: lifecycle status, execution
  position, branch/join state, active waits, accepted-event records, consumed event IDs, timer
  subscriptions, failure details, timestamps, version/epoch.
  Queryable without deserializing business state while the instance remains retained; MG-057
  defines the not-found outcome after ephemeral retirement.
- **Business state** — workflow-owned, typed (`TState`) application data encoded by the fixed
  `orcacore-json-v1` codec. The runtime gives each attempt a codec-detached copy of the last
  committed root/branch/item state. A successful attempt's winning commit replaces committed
  state; failed, timed-out, fenced, and token-ignoring late attempts are discarded. A retry
  starts from the last committed copy even when an older physical invocation is still returning.
  A durable leased retry is stricter: it cannot overlap a still-running prior in-process body;
  host-loss retry remains possible with the same operation/protection identity and reserved
  tickets.
- **Snapshot** — immutable, metadata-only view of an instance returned by public APIs
  (`InstanceId`, `DefinitionId`, `DefinitionVersion`, `Status`, timestamps, error summary…).
  Live internal instances are never exposed. Business state is read via an explicit typed
  accessor that returns a copy.
- **Activation** — the disposable in-memory execution object for a durable instance. Cache, not
  identity; evictable at safe boundaries; reconstructable by durable rehydration. An ephemeral
  instance has no persistent copy from which to rehydrate after terminal retirement.
- **Rehydration** — deterministic reconstruction of an executable activation from durable
  state (checkpoint + stream tail + wait records + definition identity). Requires no prior
  in-memory references.

### Lifecycle

- **Workflow status** — the shared `WorkflowInstanceStatus` set: `Pending`, `Running`,
  `Waiting`, `CancellationRequested`, `Completed`, `Failed`, `TimedOut`, `Cancelled`, and
  `Terminated`. `Paused` and `Parked` are not v1 public lifecycle states. Transitions form an
  explicit table with named triggers; illegal triggers are rejected.
- **Terminal state** — `Completed`, `Failed`, `TimedOut`, `Cancelled`, or `Terminated`. V1
  never reopens a terminal instance. Durable terminal activations leave active memory quickly
  and remain durably inspectable per provider retention. Accepted ephemeral instances and start
  bindings remain for the host lifetime by default; an explicit host policy can retire a physically
  settled terminal instance and its complete binding/payload ownership. A logical terminal status
  alone does not prove settlement. Unaccepted aborted provisional starts are fenced and cleaned
  after settlement in both policy modes, rather than retained as unreachable active instances.

- **Ephemeral host Closed** — irreversible refusal of new/replayed starts and
  compatible registrations, normally from ApplicationStopping; no host cancellation.
  Already-initialized pending starts may become Accepted, and accepted queries,
  waits, commands, ingress, timers, retries and grants keep ordinary behavior.
- **Ephemeral host Stopping** — only engine-hosted/public StopAsync begins cooperative
  cancellation, producer sealing and the stable join. Its gate elects acceptance
  versus abort for starts still outstanding; Closed is not that election.
- **Host Completed / Incomplete** — detached stop observations. Completed proves no
  engine-owned user/dependency/commit work remains or can be admitted. Incomplete
  gives a count/reason and requires the actual dependency owner to remain alive.
  These are host facts, not additions to WorkflowInstanceStatus. [MG-066–069, NF-032]

### Events, waits, correlation

- **Event envelope** — the normalized inbound event shape: `EventId` (dedup identity),
  `WorkflowEventContract`, `CorrelationId`, payload, timestamps.
- **`WorkflowEventContract`** — a descriptor shared by authored waits and inbound events.
  Its identity consists of an ordinal, case-sensitive `EventName` and a positive numeric
  `EventContractVersion`. Both must match.
- **CorrelationId** — first-class request-reply identity: the same value leaves with an
  outbound request and returns on the response event. Not merely a filter.
- **Wait (wait record)** — engine-owned suspension record: `WaitId`, `WorkflowEventContract`,
  `CorrelationId`, registration timestamp, branch identity, optional deadline, and
  **WaitStatus** (`Active`, `Matched`, `Cancelled`).
- **`Wait`** — the only public event-wait node. It is activation-local in ephemeral mode. In
  durable mode its registration and execution position commit before suspension; the runtime
  may evict the activation immediately and rehydrates it on wake-up. Residency is an engine
  optimization, never an author-selected semantic.
- **Matching rule** — within an instance, events match waits by contract name, contract version, and `CorrelationId`.
- **Routing modes** — a closed `WorkflowEventRoute` carried by the durable inbound envelope:
  *direct instance*, *correlation*, *definition fanout*, *subscriptions*, or *start-or-deliver*. Correlation resolves
  one active wait; fanout snapshots the complete current nonterminal target set atomically;
  start-or-deliver binds an exact definition/version/idempotency key and fixed-codec workflow input.
- **Pre-wait delivery** — durable ingress accepts and retains ownership before a matching wait
  exists. A later wait claims the persisted record without source redelivery or a hot instance.
  Ephemeral waits are process-local and make no durable acknowledgement promise.
- **Signal-stream semantics** — a versioned event contract and `CorrelationId` together identify a signal stream, not a
  loop-iteration occurrence. After one wait consumes one event, a later iteration may register
  the same pair and consume a later event. Authors that need occurrence-specific matching encode
  the occurrence in `CorrelationId`.
- **Timer** — a scheduled wake-up modeled as a durable fact plus a scheduled command
  (`TimerScheduled` → `FireTimer`), never a hidden thread timer in durable mode.

### Durable core (event-driven engine)

- **Instance stream** — append-only, per-instance sequence of **workflow events** (durable
  facts such as `WorkflowStarted`, `StepSucceeded`, `WaitRegistered`, `WaitMatched`,
  `BranchCompleted`, `JoinSatisfied`, `WorkflowCompleted`,
  `CompensationStarted`…). The write-side source of truth.
- **Command** — an intent to mutate one instance (`StartWorkflow`, `DeliverEvent`,
  `FireTimer`, `DeleteInstance`…), carrying `CommandId`, routing identity,
  timestamps, and causation/correlation metadata. Commands are not durable truth; events are.
- **Aggregate** — the deterministic in-memory decision model rebuilt from checkpoint + stream
  tail; owns runtime and business state during a command's processing.
- **Checkpoint** — materialized aggregate state at a stream version, bounding replay cost.
- **Projection** — derived provider/operator read model (instance summaries, active waits, accepted-
  event audit, history, and operational statistics) serving keyed routing and operations; it does
  not create broad application enumeration.
- **Inbox** — durable record of accepted external deliveries by global `EventId`, with per-target
  ownership for fanout and states that progress to applied or observably poisoned; provides
  restart-safe pre-wait retention and deduplication.
- **Outbox** — durable records of runtime-owned continuations, lifecycle/status, timer, internal DAG
  child intents, and workflow-authored outbound events derived in the same commit. Public workflow
  events reach only `IWorkflowEventDispatcher`; internal continuations never do.
- **DAG definition / run** — a typed acyclic graph authored through the separate
  `OrcaCore.Dag` package and driven by `OrcaCore.Dag.Hosting`. Each resultful or resultless node
  references a typed durable workflow and executes as its own child workflow instance. A node
  input projector may consume the immutable DAG-run input and typed outputs of direct successful
  resultful dependencies only; resultless nodes may be dependencies but cannot be passed to
  `OutputOf`. Internal child dispatch is a DAG implementation detail; no public
  `RunChild`/`RunChildren` node is part of the first release.

### Management and operations

- **First-release management surface** — typed definition handles register/start workflows;
  typed instance handles return immutable instance/active-wait snapshots, fixed-codec-detached
  committed root state, and typed output where declared, and expose cooperative cancellation
  request plus termination. Workflow output waits subscribe before their first authoritative output read.
  Pending DAG waits at one host and version share a subscription. Admission and renewal follow MG-005. Durable workflow output
  also rechecks a pending result within one second under MG-003. Ephemeral output and DAG terminal waits use notifications without polling.
  Caller cancellation is local to the wait. Durable `IWorkflowEventIngress` owns the closed
  [five-route event union](../../src/OrcaCore.Abstractions/Events/WorkflowInboundEvent.cs). Broad fluent
  selection, public instance enumeration/bulk retrieval, pause/resume, failed-instance retry,
  archive, and purge remain absent from the application surface; provider/operator maintenance
  owns durable retained statistics and retention policy. The ephemeral host separately owns
  automatic terminal retention under MG-054–058.
- **Lifecycle events** — first-class notifications for instance and step transitions
  (created, activated, suspended, resumed, completed, failed, timed out, cancelled,
  terminated, evicted, stuck-detected; step scheduled/started/completed/failed/retried/
  timed-out/cancelled). OB-026 distinguishes internal provisional-abort fencing from an
  application-issued termination command, and internal post-removal `evicted` observation
  from deferred archive/delete events.
- **Stuck detection** — threshold-based identification of steps/instances without progress,
  producing observable signals and queryable results.
- **Retention** — the separated policy set: active-memory eviction ≠ durable retention ≠
  archival ≠ hard deletion.
  Automatic ephemeral terminal retirement is a separate host-local lifetime policy: its count/age
  limits end retained queryability and start-key binding together, and do not prove external work
  stopped or provide durable history, public purge, or an active-work admission ceiling.
- **Resource pool / ticket** — capacity governance in two tiers: *ephemeral-only transient
  in-process pools*, named by `TransientPoolName`, bound step execution within one host and vanish on
  restart; *durable pools*, named by the distinct `ResourcePoolName`, issue **tickets** held by
  capacity-consuming work across waits and restarts — e.g. a Kubernetes Job holding
  database connections. `ResourceLeaseRequirement` combines one `ResourcePoolName` with a
  positive integer unit count through a factory-only immutable shape. One scoped structural
  `AcquireResources(request, body)` acquires its non-empty, duplicate-free requirement set
  atomically at the durable root, a root `If`/`While` nested body, or an independent durable
  root-`Parallel` branch/root-`ForEach` item when no live ancestor lease exists. A leased body
  may sequence and decorate steps, nest `If`, wait, and delay, but exposes no `Parallel`, `ForEach`, or `While`
  and cannot acquire another lease. The scope behaves like a wait when capacity is unavailable,
  holds across suspension inside its body, and releases when that body exits normally or
  failure/cancellation is causally proven pre-effect.
- **Lease scope / obligation** — one authored acquisition-scope occurrence, identified in the
  runtime protocol by an opaque runtime-generated `LeaseObligationId`. Its ownership record
  also binds the instance, continue-as-new generation, authored node, fiber occurrence, and
  scope-entry occurrence; `AuthoredLocation` or a reusable holder string alone is not a runtime
  identity. Its normative lifecycle is `Queued -> PendingCommit -> Held -> ReviewMarked ->
  AmbiguousHeld -> Quarantined -> Released`, with cancelled-before-grant and `LeaseLost` terminal
  side paths. A retryable timeout, ambiguous submission, or recovered in-flight attempt remains
  `AmbiguousHeld` while the lexical owner is recoverable, retaining the same `StepOperationId`,
  `LeaseProtectionToken`, tickets, and capacity. A successful retry alone does not erase the
  ambiguity. Ambiguous scope exit, exhaustion, cancellation, workflow deadline, forced
  termination, or abandonment transfers to `Quarantined` before progress; only trusted stop
  proof or an end-to-end fence releases it. The record carries the exact ticket set plus a
  provider ownership generation used for fenced, idempotent grant, cancellation,
  reconciliation, and release. `LeaseObligationId` is not caller-supplied and is not an
  application-authoring type.
- **Review mark / reconciliation** — a pool-configured review deadline is an auditable signal to
  reconcile a ticket with its exact committed owner state, not a TTL or proof that ownership
  ended. Marking for review does not free capacity. A live or ambiguous owner remains held; only a
  causally proven released/never-committed obligation, or a terminal owner with proven cleanup
  plus confirmed protected-work stop/end-to-end fence, may be recovered automatically. Bare
  terminal status remains capacity-reserving quarantine. Holder-driven renewal is not part of
  the baseline.
- **Lease protection / stop confirmation** — a runtime-created round-trippable
  `LeaseProtectionToken` binds external work to one exact lease obligation. A trusted host
  reconciler uses caller-created idempotent `StopConfirmationId` through the advanced generic
  `IDurableResourceLeaseRecovery` seam only after token-bound work is proven terminal, absent,
  or fenced. Neither value is workflow author identity or infrastructure-specific.
- **Lease diagnostics** — trusted in-process advanced host management uses
  `IDurableResourceLeaseDiagnostics` to enumerate outstanding obligations and query one exact
  `LeaseProtectionToken`. Immutable projections correlate workflow owner, authored scope,
  lifecycle/confirmation state, pool/units, review state, and provider generation. This is not
  ordinary application bulk management; any remote endpoint supplies authorization and
  redaction.
- **Resource-governance aggregate** — one serialized durable aggregate per configured
  `ResourceGovernancePartitionId`, owning every pool definition, atomic multi-pool request,
  queue position, ticket, review mark, resize operation, stop-confirmation binding, and
  tombstone in that partition. `IDurableResourceGovernanceStore` loads the latest full-state record and committed version for
  current recovery and performs one expected-version append. Explicit historical inspection
  still uses the full stream factory, which defensively copies and validates
  exact `1..Version` continuity; append validates and copies one non-empty
  `expectedVersion + 1..N` batch and commits all or conflicts. Four friend-only post-commit
  certification barriers cover workflow pending obligation, governance reservation, workflow
  activation, and governance ownership confirmation with immutable correlated ownership/ticket
  facts. Pool resize returns closed `Applied`/`Conflict`; `ListAsync`/`GetAsync` remain trusted
  pool administration. A per-workflow-stream-only provider cannot satisfy v1 durable leasing.

## 3.3 Conceptual layering

```text
Layer 1 — Abstractions   contracts: typed workflow references, steps, results, envelopes,
                         waits, statuses, snapshots, fixed-codec payload contracts
Layer 2 — Runtime        the engines: interpretation/decision, scheduling, routing,
                         serialization of instance execution, management surface
Layer 3 — Providers      adapters: persistence (event store, projections, inbox/outbox),
                         message dispatch, timer scheduling — relational/document DBs,
                         RabbitMQ/SQS/Kafka, etc.
Layer 4 — Companions     outward integrations and applications (for example Kubernetes/AWS
                         job schedulers) that depend on OrcaCore; OrcaCore never depends on them
```

Dependency rule: Runtime depends on Abstractions; Providers implement advanced ports;
`OrcaCore.Dag` depends directly only on the `OrcaCore` package and consumes public workflow
references. The independently approved post-gate `admit-dag-authoring-friend-boundary` contract names one
authoring-only `OrcaCore -> OrcaCore.Dag` internal friend for compiler-created validation,
diagnostic, location, fingerprint, and definition-exception values; the grant is compiled in the
independently approved Task 8.2 checkpoint `a9f835f939d683500ca231c7ba491ab8eae2aaae`.
`OrcaCore.Dag.Hosting` alone consumes the named internal durable child-start/join bridge.
The independently approved `admit-dag-hosting-runtime-view` contract specifies only
`OrcaCore.Dag -> OrcaCore.Dag.Hosting` for immutable descriptors and one evaluator,
guarded at exact non-public type/member signatures. Its contract is independently approved at `43d869fc29e7daa3ec567d4602960f458eb98492` and canonical at independently approved checkpoint `a0da21ba9597e3864a3d4134120fbb0138417bd7`; compiled and independently source-approved at checkpoint `4eb2e8d3a68e0ae7d873bd4f54c53735beefb132`, with direct-child evidence `2fdfa59a747a5d1d1667abd63a8def88168a172b`, and
does not widen the authoring grant. The durable bridge decodes successful committed outputs
before evaluation and owns fixed-codec input normalization, fingerprints, commit and child start.
Companions may depend on OrcaCore, `OrcaCore.Dag`, and infrastructure SDKs. No OrcaCore package
references a Kubernetes, AWS, or scheduler companion. User workflow code references only
application contracts plus the authoring package it selected.

### Durable DAG implementation status

[DAG handles](../../src/OrcaCore.Dag/DagFacade.cs) identify runs with `DagRunId`.
The [run store](../../src/OrcaCore.Durable.Hosting/Dag/DurableDagRunStore.cs) reads their typed streams.
See [qualification scope](12-acceptance-criteria.md#durable-dag-implementation-status).

<details>
<summary>Historical approval record — implementation status at the time of review</summary>

<!-- dag-run-contract-proposal:start -->
#### Approved durable DAG run contract; source pending (2026-10-05)

§3.3: distinct typed dag-run-v1 aggregate; never a fake workflow InstanceId. Runtime.Protocol owns records/codec and Provider.Abstractions owns operational ports; the current nine friends/graph do not change.

Full exact independently approved contract: [Task 1.1 RC-3](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-3-remediation-2026-10-05.md), with its exact API catalog. Earlier contract links below are rejected history. Approved RC-3 checkpoint e6802a3 / evidence 578593e; source pending. The four-block canonical transition is independently approved and checkpointed at 1770b2b, evidence 18bf865, activation 89e3b18. Source/provider slices remain independently reviewed and incomplete.

Rejected RC-1 predecessor (resolved lease parts retained by RC-3): Dag.Hosting owns admission/mapping coordination; Durable.Hosting owns bridge-only lease access and role-free committed child-join/cancel coordination. Provider FIFO grants one bounded mutation turn (5s lease, 15s absolute cap), then release before idle/child/capacity waits. New arrivals cannot starve prior joins/cancellation. Expired boot-host observer hints have bounded cleanup; compact changed-node events retain one current full checkpoint, not a full snapshot per event. The earlier linked contract is the rejected predecessor; the superseded rejected contract/API catalog was [RC-1 remediation](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-1-remediation-2026-10-04.md). No source, canonical sync or new friend is claimed.

Rejected RC-2 refinement (2026-10-05; superseded by RC-3 below): read/decode/evaluate/normalize immutable inputs outside all lease turns; retain one physical evaluation per node/host and completed receipts across unrelated version conflicts/capacity deferral. Short commit turns only recheck and append. No mapper time budget or expiry failure exists. Exact operational pressure/gauges, provider production/test clocks, same-host FIFO outcomes, explicit captured host-limit parameter, reachable DAG-role cancellation and StartAuthorized-only persisted state were in the rejected RC-2 successor. DG-P19–21 require real-storage evidence before source approval.
RC-3 approved contract (2026-10-05; source pending): MaxConcurrentNodes remains ONLY the PER-RUN child/start-intent ceiling, never a host-global mapper pool. The distinct internal DagEvaluationParallelismPerRun=1 uses dedicated isolated run lanes and fair round-robin dispatch; a stuck mapper retains its own lane, not another run's permit. Evaluate only the lowest Ready ordinal in the free child window, zero look-ahead, one evaluation OR receipt/run/host; successful admission rechecks authored order under the fence, never mapper-completion order. Cross-host evaluation duplicates are allowed one/run/boot host. A newly Ready lower node invalidates a higher speculative receipt to avoid single-host order deadlock; capacity/time/unrelated versions do not. Non-success joins transitively block descendants. Ready hints ack bounded local wake acceptance before mapping and continuous wrapping discovery recovers acked/lost/poisoned hints. DG-P22–24 require real-storage ordering, isolation and wake/death evidence later, not current acceptance credit. Docs 08 CP-025/027, doc 12 AC-609/611/617 and doc 17's distinct-limit taxonomy keep their existing obligations. No mapper exactly-once promise, new option or friend is introduced. The four reviewed blocks are canonical at 1770b2b; this first uncommitted source slice implements typed stream identity only, not run persistence, mapping, pumps or the durable bridge.

Transition addendum: [1.3/1.4 P3 dispositions](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-3-1-4-rc-3-transition-addendum-2026-10-05.md). Mapping may be evaluated once per run/boot host on competing hosts and after the named precommit invalidation; no exactly-once mapper invocation is promised.

<!-- dag-run-contract-proposal:end -->

</details>

## Native metadata vocabulary (issue #13; source-qualified, release pending)

Generated mode means the process uses one application source-generated JSON
metadata context under the engine-owned orcacore-json-v1 options. It is a type
contract, not a replacement serializer, provider setting or DI-owned disposable.
Reflection mode is the unchanged unconfigured JIT path. First workflow
authoring/type/codec use seals the mode, including a failing lookup. Repeating
the same registered context is a no-op; a late first registration or different
context is rejected without mutation. No public reset exists.

On .NET 10, an omittable synthetic member initializer is a generated JSON member
with AssociatedParameter.IsMemberInitializer=true and an actual JsonIgnore
condition other than Never. Its requested declared closure is unsupported in
Generated mode, for present and omitted values alike. SFE-TYPE-002 reports this
admission policy; SFE-TYPE-003 reports missing generated metadata. Reflection mode checks the value for byte-stable reconstruction. The bytes and detached values of faithful submissions remain unchanged.
Root/nested/member names and a remedy accompany the error. [NF-034, AC-563–574]

The 2026-10-25 catalogue amendment makes the existing sealed product strong-string converter factory accessible to ordinary external generated DTOs. Product type attribution is distinct from prohibited application converter settings; it does not add a codec hook or metadata/DI ownership.

## Issue #16 failure and physical-settlement vocabulary (contract approved; implementation pending)

- **Original step exception**: the exact object thrown by an ephemeral business-step
  execution body, or explicitly returned as its failed Error. Only an elected
  single-step failure exposes it, through WorkflowOutputUnavailableException.InnerException.
  It is application-owned live data, not a snapshot or protocol identity; it can
  itself reference mutable application resources. Constructor/DI, initialization,
  merge/selector/codec and lifecycle failures gain no original-object promise.
- **ExceptionType**: nullable runtime-created diagnostic text in WorkflowFailure,
  captured as the original runtime type's FullName (Name fallback), never resolved
  as a Type or used for matching. Code remains failure identity. Failure values
  and branch/item causes remain detached; true join parents have no captured type.
- **Physical-settlement receipt**: a monotonic proof on an accepted ephemeral
  handle that terminality and all instance-owned attempts, callbacks, pending
  commits and final continuations have finished. Idle zero work is insufficient.
  It grants no payload pin, runtime lookup, mutation, global tombstone, child-process
  join or root-provider disposal permission. Its passive observer owns no host
  obligation; its success survives retirement and correct host-owner disposal.
- **Retention eligibility** additionally requires query pins to release. Settlement
  does not wait for unrelated query pins or retirement-cleanup diagnostics. A
  terminal status, output wait, cancelled observer or failed unaccepted start does
  not substitute for physical proof. MG-070/071 and CR-014/016 govern this amendment.

**Workflow value representation.** A boundary captures the fixed-codec bytes for the declared type. A faithful detached value re-encodes to exactly those bytes, including ordered collections. Application equality and unencoded CLR members do not define this representation.

## Instance execution authority

A turn is one bounded, non-reentrant decision interval for one workflow. A local activation
identifies a live reader, including its incarnation. A durable execution grant binds a store
incarnation and workflow stream InstanceId to a boot identity and an increasing epoch.
Generation, partition settings and definition version do not subdivide the key. A physical
dispatch identifies one invocation under that grant. Its activity record and return receipt
carry evidence only. A resource ticket reserves business capacity. A queue claim assigns
delivery work. Neither confers permission to advance a workflow. See CR-040, DU-060 and DR-035.

## Typed event and catalog vocabulary

- **Manifest** — immutable role-to-schema bindings for a versioned workflow, separate from the structural plan fingerprint. A schema describes supported serialized values. A nominal proof identifies a particular deployed reader.
- **Subscription** — named instance interest in a fixed set of typed concrete events, optionally filtered by one exact correlation. The declaration can exist without a waiting fiber.
- **Delivery** — one independently settled obligation to one recipient. An unresolved exclusive reply can await a recipient by key.
- **Capability** — verified boot-local ability to execute a definition or read or write a concrete event. The execution grant remains necessary for authoritative progression.

## Ordinary execution resources

An ordinary resource is an ordinal key attached to one named step occurrence. A grant covers one physical invocation. A start is a single authorization. A logical lane has its own start history and has no connection affinity. A class shares the parent budget.
