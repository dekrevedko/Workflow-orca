# 12. Acceptance Criteria Catalog (AC)

Consolidated, numbered acceptance criteria. Each criterion is stated Given/When/Then and
tagged with the requirements it verifies. Groups: core (AC-0xx), events/waits (AC-1xx),
composition (AC-2xx), durable (AC-3xx), deferred-saga reservations (AC-4xx),
management/operations (AC-5xx), and fanout/DAG (AC-6xx). Criteria marked **[provider]** belong to the provider
certification suite (PR-024).

**Scenario criteria by reference:** the job-scheduler criteria (`JS-AC-001…016`) live in
[14-driving-scenario-eks-job-scheduler.md](14-driving-scenario-eks-job-scheduler.md) §14.4
next to the `JS-` requirements they verify, and are part of this catalog by reference —
phase gates (document 13) cite them alongside `AC-xxx`.

**Coverage classes** (see NF-012): (1) *direct* — a behavioral requirement is named in a
criterion's tag; (2) *certification* — provider invariants verified by the reusable
**[provider]** suite; (3) *structural* — contract shapes, pipeline structure, port
definitions, and API-surface rules are verified by unit tests in the implementation
program and exercised indirectly by many criteria here, without a dedicated AC each.

## Core runtime (AC-0xx)

- **AC-001** *Straight-line completion* — Given `Init → Step → End`, when started, the
  instance reaches `Completed` and business state reflects the step's writes. [CR-010,
  CR-020]
- **AC-002** *Conditional branch* — Given `If`, exactly one branch executes (then/else per
  condition) and flow continues after the block. [CR-010]
- **AC-003** *Root loop repeats until false* — Given root `While` true for 3 iterations, the body runs
  exactly 3 times and the workflow completes after the 4th check. [CR-010]
- **AC-004** *Step failure* — Given a failing/throwing step, the instance reaches `Failed`,
  later steps do not execute, and error details are inspectable. [CR-014]
- **AC-005** *Terminal instances never reopen* — Given `Completed`, `Failed`, `TimedOut`,
  `Cancelled`, or `Terminated`, cancellation request/termination returns the exact
  already-terminal outcome, direct durable event ingress returns
  `Rejected(DirectInstanceTerminal)`, and no retry/resume member exists. [CR-030, MG-010..013]
- **AC-006** *Serialized outcome under concurrency* — Given a waiting instance and two
  concurrent resume attempts, one valid sequential outcome results; no double continuation.
  [CR-040]
- **AC-007** *Racing branch completions serialize* — Given root-`Parallel` branches completing
  concurrently, private branch outcomes commit in a serial order, pure merge evaluation may
  repeat, and exactly one join/replacement-state commit wins. [CR-040, CP-002/005]
- **AC-008** *Builder validation accumulates* — Given a definition with several structural
  errors, build reports all of them together. [CR-002]
- **AC-009** *No live-instance leakage* — Given any public API result, mutating it does not
  affect engine state; typed state reads return copies and mismatched types fail clearly.
  [CR-021]
- **AC-010** *Completion blocked by unresolved runtime work* — Given outstanding
  runtime-owned waits/timers at an apparent terminal path, completion is rejected or the work
  is cancelled per explicit policy. [CR-032]
- **AC-011** *Notification-driven completion bridge* — Given a resultful workflow start or handle,
  its output wait subscribes and rechecks authoritative state. Given a DAG-run handle, its pending
  terminal wait joins a shared observation or subscribes and rechecks. Both waits observe terminality
  across registration races without casts.
  Ephemeral output and DAG terminal waits need no periodic reads. A pending durable output wait
  observes remote completion without a hint on the MG-003 one-second schedule. Deterministic
  checks cover read counts, serialization, coalescing, cancellation, shutdown, disposal, deletion
  and query failure. Caller cancellation cancels only the local wait. Terminal workflow without output throws
  typed `WorkflowOutputUnavailableException`; all five workflow terminal statuses remain
  representable.
  [CR-016, CR-021, CR-030]
- **AC-012** *Typed output and fixed outcome commit together* — Given
  `End<TOutput>(selector, outcome)`, completion exposes the projected typed output and optional
  fixed `WorkflowOutcomeName` atomically. `End()` is resultless/unnamed; null/default/empty
  outcome values reject; no dynamic outcome-name selector compiles. [CR-008, DU-043]
- **AC-013** *Runtime-owned quantum yields fairly* — Given a runnable workflow that reaches
  its host segment budget, completed transitions remain committed, a successor continuation
  is left, the instance lane is released, and execution resumes without an author `Yield`
  member or duplicate committed transition. [CR-017]
- **AC-014** *Graceful cancel* — Given a running instance with an in-flight step and active
  waits, when cancelled, the step observes its `CancellationToken`, waits and timers move to
  `Cancelled`, definite cleanup or lease-quarantine transfer commits, and the instance reaches
  `Cancelled`. [CR-031, EV-044]
- **AC-015** *Forced terminate* — Given a running instance, when terminated, no further step
  execution occurs beyond the current commit boundary, runtime-owned waits/timers are
  forcibly resolved, no policies run, and the instance commits `Terminated`.
  [CR-031]

- **AC-016** *Mode-first authoring and shared compilation* - Ephemeral and durable factories
  expose only their positive capability allowlists; `Build()` and `TryBuild()` produce the
  same compiled plan or the same ordered diagnostics, and unsupported manually constructed
  nodes fail before registration. [CR-001/002/009, DU-002]
- **AC-017** *Staged signatures compile as approved* - Public compile fixtures use the exact
  staged `Init`/body/`End`, branch/item-private state, typed return, replacement-state merge,
  and typed DAG shapes in document 17 without compatibility overloads or deferred members.
  [CR-001/009, CP-001]
- **AC-018** *Package dependency graph is exact* - Architecture tests accept every declared
  tier edge, including Provider.Abstractions to Runtime.Protocol, and reject the reverse edge,
  application-to-advanced references, and provider-to-engine references. [PR-004]
- **AC-019** *Domain identities are not interchangeable primitives* - Public compile/signature
  fixtures require validated immutable `DefinitionId`, positive `DefinitionVersion`,
  `EventName`, `WorkflowOutcomeName`, `AuthoredBranchId`, `ResourcePoolName`,
  `TransientPoolName`, `StartIdempotencyKey`, `DagNodeId`, `CorrelationId`, `EventId`,
  `StopConfirmationId`, `ResourcePoolOperationId`, and `ResourceGovernancePartitionId` through
  private constructors plus the sole public `Create(string)` factory, and runtime-created
  `InstanceId`, `WaitId`, `StepOperationId`, `LeaseProtectionToken`, and `DagRunId` through their
  approved parser/converter paths. Caller-created values expose no public constructor, `New`,
  `Parse`/`TryParse`, implicit conversion, raw-string overload, or construction alias; runtime
  identities expose no `Create`. Raw strings and cross-family values do not compile, and
  null/default or invalid constructed values fail before persistence. `DefinitionId.New()` is
  never empty, and canonical `Guid.Empty` text is rejected by `DefinitionId`, `InstanceId`,
  `WaitId`, and `DagRunId` parse/try-parse paths. [CR-004/008/009/022, EV-003, CP-001,
  DU-053/056, MG-060]
- **AC-020** *Step operation is stable and attempt is not identity* - Retrying, replaying, or
  replacing the durable host preserves one `StepOperationId`. `AttemptNumber` is a durable
  retry-policy ordinal: operation ID, ordinal, absolute attempt deadline, and in-flight dispatch
  marker commit before first dispatch; host-loss replay before a winning transition reuses them,
  while only a committed retry transition increments the ordinal. Another loop
  visit, branch, item, or continue-as-new generation receives a new operation ID. [CR-019,
  DU-056]
- **AC-021** *Lambda steps are mode-safe* - Ephemeral builders accept the approved sync/async
  lambda bodies; durable builders expose no lambda overload and accept named DI-created step
  types. [CR-013a]
- **AC-022** *Structural fingerprint and opaque-code versioning are honest* - Registering the
  same identity/version with changed node/member structure, strong values, referenced types,
  static request values, or codec format returns a typed fingerprint conflict. Changing only a
  selector/projector/merge/output body, step configuration, DAG mapping logic, or external-
  request construction does not pretend to change the fingerprint and is accepted only under a
  new `DefinitionVersion`; guards document this mandatory author action. [CR-004, DU-040/041]
- **AC-023** *Attempt-local state is isolated* - A step mutates its state copy, then fails or
  times out while ignoring cancellation. A retry starts from the last committed copy, may run
  while the old body still returns, and only its winning success can replace committed state;
  `ReplaceState` supports immutable/value state. [CR-011/018/043]
- **AC-024** *The v1 codec is fixed* - Registration accepts supported `orcacore-json-v1` type
  graphs, rejects unsupported cyclic/polymorphic graphs, and produces identical bytes for the
  same normalized graph/order across hosts. No serializer replacement hook exists. [PR-016]
- **AC-025** *Retry surface is exact* - `WithRetry(maxAttempts, fixedDelay?)` counts the initial
  policy attempt, accepts zero/non-negative fixed delay only, and exposes no predicate, backoff
  family, terminal callback, definition-wide retry, or failed-instance retry. Business failure,
  normalized exception, and step-attempt timeout consume attempts; cancellation/deadline,
  validation/codec/lease/runtime-invariant and commit-conflict paths do not. Duplicate/misplaced
  decorators fail at authoring. An uncertain host-loss replay reuses the current attempt and does
  not consume the budget, so `maxAttempts = 1` permits replay of attempt one but no policy retry.
  [CR-006]
- **AC-026** *Hosting roles are explicit* - Compile/startup fixtures expose only
  `AddOrcaCoreEphemeralEngine`, `AddOrcaCoreDurableEngine`, callback-only
  `AddOrcaCoreDurableEventIngress`, dev/test `AddOrcaCoreInMemoryDurableProvider`, production
  `AddOrcaCorePostgreSqlDurableProvider(PostgreSqlDurableProviderOptions)`, experimental
  `AddOrcaCoreSqlServerDurableProvider(SqlServerDurableProviderOptions)`, and
  `OrcaCore.Dag.Hosting.AddOrcaCoreDag`. Durable-engine/callback roles own
  `IWorkflowEventIngress`; the durable hosting assembly owns the `IWorkflowEventDispatcher` port,
  the application registers its implementation, and the durable engine consumes it for authored
  `Publish`. PostgreSQL and experimental SQL Server each supply one complete certified role. Conflicting roles,
  incomplete providers, DAG without durable engine, catch-all registration, individual port
  registration, and serializer replacement fail or are absent. [PR-040]

- **AC-027** *Public failure codes are stable* - Every public runtime exception derives from
  `OrcaCoreException`, exposes its authoritative nonblank fixed `Code`, and round-trips without
  using CLR type names or messages as protocol identity. Normalized arbitrary author/integration
  exceptions use the documented generic code, and result helpers preserve structured conflict/
  failure values. [CR-009, PR-024]
- **AC-028** *Authoring lifecycle freezes atomically and rejects invalid handles* - Given one
  authoring session, root fan-out moves it from `Open` to `JoinPending`, one join winner returns a
  successor `Open` epoch, and a root terminal freezes one immutable snapshot. Stale, superseded,
  escaped callback-local, duplicate-join, post-terminal, and losing concurrent handles reject with
  the catalogued lifecycle diagnostic before graph mutation; repeated build/validation preserves
  structure, diagnostics, and fingerprint. [CR-009a]
- **AC-029** *Failure provenance survives creation, propagation, aggregation, and codec* - Given
  root, branch, and item failures, each receives one immutable authored location and runtime-created
  occurrence at creation. One-failure propagation preserves the failure unchanged; a multi-cause
  join creates one owning failure while retaining each cause, authored branch order, dynamic item
  index order, and non-negative item indexes. `orcacore-json-v1` round-trips the closed
  `root`/`branch`/`item` graph and rejects unknown versions or discriminators, missing variant data,
  negative indexes, and malformed payloads rather than coercing them. [CR-014a]
  Normative companions: [`quality-and-verification` executable evidence](../../openspec/specs/quality-and-verification/spec.md#requirement-authoring-lifecycle-fingerprint-coverage-and-failure-provenance-are-executable),
  [`structured-fiber-execution` join ordering](../../openspec/specs/structured-fiber-execution/spec.md#requirement-join-policies-define-one-scope-outcome), and the
  [public-contract companion](17-selected-mode-capability-matrix.md).

Host lifetime coverage AC-543–554 preserves AC-014 single-instance cancellation.
ApplicationStopping only closes admission; it does not issue those instance commands.
Natural/event/retry-or-delay completion and initialized pending-start acceptance in
Closed are distinct from later Stopping cancellation/join.

## Events, waits, timers (AC-1xx)

- **AC-101** *Wait parks the requesting fiber* — Executing `Wait` creates one inspectable
  active wait and parks only its requesting fiber; status is `Waiting` only when no sibling is
  runnable. Durable registration is cold-evictable without another authoring member.
  [EV-021, EV-040]
- **AC-102** *Matching event resumes exactly once* — A matching event resumes from the wait
  point once, with the payload available to the next step. [EV-022, EV-023]
- **AC-103** *Non-matching event does not resume* — A different contract name, contract version, or
  `CorrelationId` leaves the wait active. With the same correlation ID, an `Approval` v1 event
  cannot resume an `Approval` v2 wait. [EV-020]
- **AC-104** *Durable pre-wait event is retained* — **[provider]** Direct or correlation ingress
  accepted before its matching wait persists, survives host replacement, and is claimed by the
  later wait without broker redelivery. Ephemeral waits make no durable acknowledgement promise.
  [EV-030, DU-030]
- **AC-105** *Global event identity is stable* — The same `EventId` and normalized envelope is a
  duplicate before or after route/target progression; changed content is `EventConflict`. Fanout
  deduplicates each retained target independently. [EV-031]
- **AC-106** *Correlation routing resumes exactly one* — With multiple waiting instances on
  distinct correlations, a correlation route resumes only the unique match. [EV-010/011]
- **AC-107** *Ambiguous wait registration is rejected* — A second active exclusive registration for
  `(DefinitionId, WorkflowEventContract, CorrelationId)`, including inside one instance, throws
  `AmbiguousWaitRegistrationException` before parking or changing the index. [EV-011]
- **AC-108** *Definition fanout has stable membership* — **[provider]** First acceptance snapshots
  the complete current nonterminal persisted target set atomically; empty is valid, later instances
  are excluded, redelivery reuses the set, and every target progresses or poisons independently.
  [EV-010/030/031]
- **AC-109** *Loop waits are a signal stream* — Each `While` iteration gets a fresh `WaitId`;
  after one event consumes the active wait, a later iteration may reuse the same contract name, version,
  and correlation ID and consume a later event. Occurrence-specific authors encode the occurrence in `CorrelationId`. [EV-043]
- **AC-110** *Parallel waits isolated by branch* — With different waits in branches of one root
  `Parallel`, one matching event resumes only its branch. [EV-021, CP-001]
- **AC-111** *Timer completes after due time* — A delay/timer step continues the workflow
  exactly once after its due time. [EV-050]
- **AC-112** *Timer/event race deterministic* — Waiting on event + timeout simultaneously,
  exactly one runtime-owned obligation wins and the loser is cancelled. A timeout winner fails
  the current root/branch/item with `WorkflowWaitTimeoutException`; `WhenAllOutcomes` exposes a
  nested failure as data and no timeout callback runs. [EV-051]
- **AC-113** *Attempt and workflow deadlines differ* — Exceeding `WithStepTimeout` fences one
  attempt, discards/fences its copy with `StepAttemptTimeoutException`, and a retry receives a
  new attempt deadline/number while keeping `StepOperationId`; `CompleteWithin` remains anchored
  at workflow start across admission, waits, retries, restart, and `ContinueAsNew`, then commits
  terminal `TimedOut` with `WorkflowDeadlineExceededException` and suppresses merges. [CR-018,
  EV-052, MG-041] Host-loss replay before the attempt-timeout winner commits reuses the persisted
  attempt deadline/number and never resets either bound.
- **AC-114** *No accepted-event loss around apply commit* — **[provider]** A crash before the
  consuming transition leaves the wait `Active` and the accepted record re-matchable; a crash
  after commit cannot double-apply it. Source acknowledgement after `Accepted`/`Duplicate` does
  not lose the event.
  [EV-032, DU-020/030]
- **AC-115** *Internal keyed routing has no public bulk promise* — Routing uses runtime-owned exact
  keys without an application-visible collection; public instance enumeration, multi-ID/filter
  retrieval, count/statistics, and bulk mutation are absent/deferred. [EV-013, MG-001/004]
- **AC-116** *Closed acceptance and portable dynamic wait* — Durable ingress returns only
  `Accepted`, `Duplicate`, or `Rejected` with `EventConflict`, `DirectInstanceNotFound`,
  `DirectInstanceTerminal`, `StartConflict`, or `FanoutLimitExceeded`. Invalid arguments remain
  exceptions. Structural `Wait` and dynamic `StepResult.WaitForEvent` both create one correctly
  owned obligation in each mode. [EV-012, EV-030/031, EV-045]
- **AC-117** *EventName equality is provider-independent* - `EventName.Create("Approval")` and
  `EventName.Create("approval")` are distinct, leading/trailing whitespace is rejected rather
  than trimmed, scalar round-trip preserves the exact value, and correlation routing returns the
  same result through every certified provider regardless of its default collation.
  [EV-003/020, PR-024]
- **AC-118** *Route union is exact* — Reflection and fresh-package consumers expose exactly direct,
  correlation, definition-fanout, subscriptions and start-or-deliver routes. Start-or-deliver keeps fixed-codec
  workflow input and `StartIdempotencyKey` distinct from the event payload and rejects
  incompatible existing bindings before ownership. [EV-010]
- **AC-119** *Durable Publish is transactional and isolated* — A durable authored `Publish` commits
  one fixed-codec workflow event atomically with workflow state, retries with the same event
  identity, and reaches only `IWorkflowEventDispatcher`; internal continuation records never do.
  [EV-060, DU-031/033]
- **AC-120** *Acceptance defines broker acknowledgement* — Only `Accepted` or `Duplicate` permits
  the source to acknowledge. Rejections retain no false ownership, while unresolvable accepted
  records become observable poison rather than disappearing. [EV-012/030/032]

## Composition (AC-2xx)

- **AC-201** *Join commit exactly once* — Root `Parallel` + `WhenAll`: the pure merge may be
  reevaluated, but replacement state and continuation commit exactly once after all branches
  succeed. [CP-002/005]
- **AC-202** *Order-insensitive outcome* — Branches completing in different orders across
  runs yield the same committed outcome. [CP-003]
- **AC-203** *Graph-shape insensitivity* — Adding a structurally irrelevant no-op step does
  not change join/continuation behavior. [CP-003]
- **AC-204** *WhenAllOutcomes exposes every branch result* — Closed success/failure outcomes
  arrive in authored order; no cancelled variant exists. The pure merge stores a summary and a
  following `If` can decide business acceptance. [CP-003]
- **AC-205** *No automatic sibling cancellation* — A failing branch does not cancel a sibling
  under either v1 join. `WhenAll` waits for all success/failure and fails without merge;
  `WhenAllOutcomes` waits for all and commits one merged replacement. Ancestor cancellation,
  termination, or deadline suppresses both merges rather than creating cancelled branch
  outcomes. [CP-002/003/004]
- **AC-206** *Nested composition allowlist* — Nested `If` compiles in every approved nested
  body. `Parallel`, `While`, and `ForEach` compile only in the root sequence; they are absent
  from nested, branch, item, and leased builders and fail validation on a hand-built nested
  graph. [CP-032]

## Durable execution (AC-3xx)

- **AC-301** *Durable wait survives restart* — **[provider]** A workflow suspended in a
  durable wait remains resumable after host stop/start. [DU-013, EV-040]
- **AC-302** *Rehydration restores committed state only* — **[provider]** After a crash
  mid-execution, rehydration restores the last committed state; no partial transition
  observed. [DU-020]
- **AC-303** *Removed wait/yield names are absent* — Public assemblies, builders, reflection
  guards, and compile fixtures contain no `WaitLong` or author `Yield` alias, obsolete
  tombstone, or placeholder. [CR-017, EV-040]
- **AC-304** *Every durable wait is cold-capable* — After ordinary `Wait` registration
  commits, the activation may be evicted; a later matching event rehydrates and resumes it.
  Keeping it resident is behaviorally equivalent. [EV-040, MG-050]
- **AC-305** *Restart-safe dedup* — **[provider]** Duplicate events delivered before and
  after restart produce no duplicate committed outcomes. [DU-030]
- **AC-306** *Version and structural-fingerprint binding* — An instance started under version
  N remains bound to N, fixed codec format, and its structural fingerprint as newer versions
  deploy. [DU-040]
- **AC-307** *Same-version structural drift fails explicitly* — **[provider]** Registering the
  same identity/version with another structural fingerprint returns a typed conflict. Opaque
  code changes are exercised under a new version because they are intentionally not hashed.
  [DU-041]
- **AC-308** *Durable inspection without payload* — Operators query instances by status,
  definition, version, and wait state from durable metadata only. [DU-070]
  **Partial verification.** The [cold recovery test](../../tests/OrcaCore.Integration.Tests/CurrentSurface/ColdRecoveryTests.cs)
  finds active waits by definition, event name, event contract version and correlation.
  It checks status and workflow definition version on the returned metadata. The
  [projection store](../../src/OrcaCore.Provider.Abstractions/ProviderPorts.cs) still lacks
  instance filters for status and workflow definition version. Full AC-308 remains open.
- **AC-309** *Concurrent durable resume serializes* — **[provider]** Racing resume attempts
  on a durable instance produce exactly one committed outcome. [DU-022]
- **AC-310** *Outbox dispatches after commit and preserves kind isolation* — **[provider]** No
  continuation, lifecycle, child intent, or workflow-authored public event dispatches unless its
  outbox record committed with the state transition. `IWorkflowEventDispatcher` receives only
  public workflow events; internal pumps never receive them. Failures preserve the documented
  at-least-once identity and poison behavior. [DU-031/032/033]
- **AC-311** *Idempotent start* — `StartOrGetAsync` with a repeated `StartIdempotencyKey` returns
  the existing instance; case variants are distinct, provider restart preserves the binding,
  and the key cannot be passed as an `InstanceId`. Reuse against a different definition,
  version, structural fingerprint, or fixed-codec `PayloadFingerprint` returns stable
  `StartIdempotencyConflict` rather than an instance from the wrong typed handle. Exact scalar
  round-trip and provider-independent equality hold within the configured serialized-envelope
  limits. [DU-053, PR-024]
- **AC-312** *History pressure observable* — Growing stream/checkpoint/outbox volume is
  detectable through supported statistics. [DU-052, MG-031]
- **AC-313** *Continue-as-new preserves the right continuity* — Root rollover commits a fresh
  generation/replacement state under the same instance/definition/version/fingerprint and
  original workflow deadline only after every owned obligation and lexical lease scope exits.
  [DU-042]
- **AC-314** *Retention-safe cleanup; public purge absent* — **[provider]** Provider cleanup
  never removes active instances, in-flight handling, lease obligations, or required tombstones;
  public `Archive`/`Purge` members and fixtures are absent. [DU-051, PR-022]
- **AC-315** *Multi-node single mutator* — **[provider]** With multiple hosts able
  to process one instance, only one live grant authorizes dispatch and commit at a time. [DU-060]
- **AC-316** *No critical persistence in shutdown hooks* — A host killed before deactivation
  hooks run loses nothing: transitions were committed at safe boundaries. [DU-021]

- **AC-317** *In-memory durable hosting is honest* - Selecting the in-memory durable host
  outside explicit development/test use emits the required diagnostic, and no restart-
  durability sample or claim is published for it. [DU-001]
- **AC-318** *Registration is explicit and inferable* - `IWorkflowDefinitionRegistry` returns
  the correct typed definition handle; `StartOrGetAsync` compiles without a phantom state
  generic, and no start-by-raw-identity overload can register implicitly. [DU-054]
- **AC-319** *Split-host event progresses exactly once* - A definition-less callback host
  returns `WorkflowEventAcceptanceResult.Accepted` only after inbox ownership commits; the
  definition-owning host later progresses exactly once. The result does not expose whether
  progression happened inline. [DU-030/031, DU-055]
- **AC-320** *External report is event-idempotent* - A watcher reuses one `EventId` for retry
  or redelivery of the same logical report; the event commits once and a duplicate returns the
  stable duplicate outcome without resuming twice. [DU-030/056]
- **AC-321** *Create-or-observe identity survives retry and split hosts* - A bounded durable
  step retry/replay presents the same `StepOperationId` to an application adapter; a later
  loop/item/branch/generation occurrence receives another ID. No public external-job facade or
  job-specific identity is required. [CR-019, DU-055/056]

The shared typed StartOrGetAsync contract is unchanged. AC-545/546 separately prove
ephemeral Closed rejects new/replayed/queued-pre-Init calls while an initialization
admitted before close may finish normally and return Accepted; only Stopping elects
acceptance versus abort. This grants no durable-style effect-safe replay guarantee.

## Deferred saga scenario reservations (AC-4xx)

These scenarios preserve future compensation intent only. They are excluded from v1 gates and
must not have positive public-surface fixtures until document 07's amendment gate is approved.

- **AC-401** *Success without compensation* — All forward steps succeed → saga `Completed`;
  no compensation runs. [SG-013]
- **AC-402** *Failure triggers compensation* — A failing step after completed forward steps
  starts compensation for eligible steps. [SG-011]
- **AC-403** *Deterministic compensation order* — Compensations run in reverse
  committed sequence order for linear actions and reverse canonical authored order for
  sibling-fiber actions, or a deterministic plan-bound per-scope override. Equivalent
  completion interleavings produce the same order. [SG-010]
- **AC-404** *Compensation failure observable* — A failing compensating action yields the
  distinct `CompensationFailed` outcome. [SG-013]
- **AC-405** *Timeout/compensation interaction* — A forward-step timeout applies the
  documented timeout outcome and compensation policy. [SG-014]
- **AC-406** *Durable saga resumes without duplication* — **[provider]** Host restart
  mid-saga resumes from durable state without duplicate forward or compensating actions.
  [SG-020]
- **AC-407** *Compensation audit complete* — A compensated saga shows forward actions,
  compensations, order, and outcome on inspection. [SG-021]
- **AC-408** *Manual recovery recorded* — An allowed operator recovery on
  `CompensationFailed` transitions per policy and records the intervention. [SG-022]
- **AC-409** *Repeated compensation idempotent* — Re-requesting compensation produces no
  duplicate effects. [SG-012]

## Management & operations (AC-5xx)

- **AC-501** *Snapshot is complete and immutable* — A handle snapshot exposes the exact
  definition binding, status, timestamps, outcome/failure, and ordered active-wait snapshots;
  wait snapshots own their optional structural deadline, and terminal workflow timeout appears
  through status/failure. It intentionally omits the absolute workflow deadline and active
  step-attempt ordinal/deadline/outcome, which remain telemetry/runtime facts; lease quarantine is
  queried separately through trusted diagnostics. Constructing or mutating a copy grants no
  authority. [MG-001/002/005]
- **AC-502** *Root-state query is honest* — `GetStateAsync<TState>` returns a fixed-codec-
  detached copy of only the last committed root state, rejects type mismatch, and never exposes
  private branch/item or in-flight attempt state. A durable query with an absent checkpoint
  reports typed state absence for an existing instance and typed instance absence after purge.
  [MG-003]
- **AC-503** *Typed output variants are closed* — Resultful handles return `Pending`,
  `Available`, or `Unavailable`; resultless handles have no output member. [MG-003]
- **AC-504** *Cancellation request is idempotent* — A live instance returns `Requested`, a
  repeat returns `AlreadyRequested`, and a terminal instance returns `AlreadyTerminal`; the
  public status passes through `CancellationRequested` when work remains. [MG-010]
- **AC-505** *Termination is idempotent and fenced* — Termination returns `Terminated` once and
  `AlreadyTerminal` thereafter, prevents progression, and quarantines ambiguous protected work
  rather than claiming it stopped. [MG-010, MG-064]
- **AC-506** *Eviction never duplicates mutators* — Under concurrent eviction/reactivation
  pressure, at most one logical mutator exists. [MG-052]
- **AC-507** *Stuck step signal* — A step exceeding its host threshold emits a stuck lifecycle
  event and appears in host/operator projections. [MG-040]
- **AC-508** *Stuck instance signal* — A non-progressing non-terminal instance beyond its host
  threshold emits a stuck event and is queryable operationally. [MG-040]
- **AC-509** *Lifecycle recording* — Significant transitions record lifecycle events per the
  documented durability guarantees. [MG-020/021]
- **AC-510** *Retry policy bounded and isolated* — `maxAttempts` includes the initial attempt;
  it counts durable policy attempts rather than physical crash-replay invocations. Optional fixed
  delay is honored, failed/timed-out copies are discarded, the in-flight marker commits before
  first dispatch, uncertain host-loss replay reuses the same attempt coordinate/deadline, and no
  duplicate commit occurs. [CR-006/011]
- **AC-511** *Concurrency limits honored* — Path tokens, step throttles, ephemeral transient
  pools, DAG node limits, and durable leases enforce their distinct lifetimes without breaking
  per-instance serialization. [MG-060/061]

The following IDs are explicit **deferred-surface reservations** and are excluded from v1 gates:

- **AC-512** `Pause`/`Paused` absence and future admission semantics. [MG-013]
- **AC-513** Future pause-window event/timer buffering semantics. [MG-013]
- **AC-514** Future `Resume` replay semantics. [MG-013]
- **AC-515** Future paused-state restart semantics. [MG-013]
- **AC-516** Future bulk-selection/destructive breadth safety. [MG-004]
- **AC-517** Future resume-with-discard semantics. [MG-013]

No v1 positive fixture may reference those members/statuses; absence guards are the only
first-release evidence for AC-512…517.
- **AC-518** *Durable pool admission and accounting are exact* — **[provider]** Given a
  durable pool of capacity N and many instances across definitions, every grant proves that
  reserved units (`PendingCommit`, `Held`, `ReviewMarked`, `AmbiguousHeld`, or `Quarantined`)
  plus that request's units for the pool do not exceed N. Queued/released/cancelled requests
  reserve zero.
  A downward resize below existing reservations records debt as
  `max(0, reserved - configured)`, revokes nothing, and permits no new grant until exact release
  or upward resize clears the debt and the next request fits — including across restart,
  grant/cancel races, and reconciliation through one partition-wide expected-version aggregate.
  Pool-definition `Capacity` remains the immutable creation value: after resizing N to M, a host
  restarted with the original N definition succeeds without resetting current capacity M
  or debt, while presenting a changed creation value fails startup even when it equals M.
  [MG-062/065, PR-017]
- **AC-519** *Acquisition-as-wait with FIFO grant* — Given an exhausted pool, a requesting
  fiber parks (cold-capable) and resumes when a ticket frees, in request order, while an
  unrelated runnable sibling may continue.
  [MG-062]
- **AC-520** *Scoped exact-owner release and forced-stop quarantine* — Normal lexical-body
  completion and causally definite failure/cancellation release the exact lease obligation and
  ticket/unit set once before branch/item return, merge, or parent resume. Retryable timeout,
  ambiguous submit, or recoverable host loss first retains same operation/token/tickets/capacity
  as `AmbiguousHeld`; no next in-process leased retry overlaps a still-running prior body, host-
  loss retry requires CR-018 proof, and success alone does not erase ambiguity. Ambiguous scope exit,
  exhaustion, cancellation, deadline, forced termination, or abandonment transfers to a
  capacity-reserving `Quarantined` state before progression; terminal status alone never frees it.
  Confirmed stop or an end-to-end protected-resource fence then permits exact release once. An isolated
  no-waiter/no-resize case restores numeric pre-acquisition capacity; a contended case may
  transfer freed units directly to the next waiter while preserving conservation. [MG-062/065]
- **AC-521** *Review marks trigger reconciliation; they are not a TTL* — **[provider]** Reaching a
  pool-owned review deadline records one auditable/queryable `ReviewMarked` fact while capacity remains
  held. An exact live or reconstructable owner remains held without renewal; a causally proven
  released/never-committed owner, or terminal owner with committed cleanup plus confirmed stop
  or end-to-end fencing, is recovered exactly once; bare terminal/`AmbiguousHeld` state is reserved
  for operator action; and a missing ticket/fence produces `LeaseLost` rather than silent
  reacquisition. [MG-064]
- **AC-522** *All-or-nothing multi-pool grant* — A fiber occurrence requesting tickets from
  several pools never holds a partial set while waiting for the rest. [MG-063]

- **AC-523** *Internal remediation stays outside application handles* - Malformed continuation/
  runtime-state faults never guess position or hot-loop; application handles expose no stream
  version, `Rearm`, `Resume`, or management `Retry`, and committed timestamps come from the
  runtime clock. [MG-014, MG-032]
- **AC-524** *Concurrency lifetimes and modes remain distinct* - Compile/API fixtures distinguish
  per-step throttle, ephemeral-only host-local transient pool, per-instance path token, DAG-node
  ceiling, and persisted durable lease. A blocked fiber
  releases the instance turn; every lexical acquisition-scope exit performs exact release or
  transfers forced-stop cleanup to a capacity-reserving quarantine obligation, while expiry
  only marks and initiates exact owner reconciliation. Forced termination cannot release a
  transient slot while its actual guarded body still runs. [MG-060/061/062/064]
- **AC-525** *Durable acquisition ancestry is deadlock-safe* - Path-sensitive compiler tests
  allow mutually exclusive `If` scopes, sequential same-fiber scopes, a fully lexical root-loop
  scope per iteration, independent root-`Parallel` branches/root-`ForEach` items, and a parent
  acquisition after child release; leased builders expose no `Parallel`, `ForEach`, or `While`;
  reject acquisition inside an active ancestor lease and `ContinueAsNew` before scope exit.
  Runtime tests reject the same violations before pool mutation for manual/stale plans.
  [MG-063]
- **AC-526** *Dynamic lease selection is replay-stable* - A null request, invalid requirement,
  or duplicate pool fails before provider mutation. `ResourceLeaseRequest.Create` cannot be
  empty, copies its inputs, and rejects null items. A valid normalized selection commits before
  acquisition and is reused after restart; the selector may retry only before that commit. A
  static or dynamic request naming any unconfigured durable pool fails with
  `ResourcePoolNotConfiguredException` / `WF-RESOURCE-POOL-NOT-CONFIGURED`, reports the complete
  missing-name set, and creates no queue entry, ticket, operation, or provider mutation.
  [MG-062]
- **AC-527** *Grant versus cancellation has one outcome* - **[provider]** A race among grant,
  owner cancellation/failure/forced-terminal cleanup, and host restart leaves one active exact
  obligation, one exact release, or one exact capacity-reserving quarantine, never a ghost
  ticket, partial request, or lost capacity. Cancellation winning while `Queued` commits
  cancelled-before-grant with zero units; reservation winning first retains `PendingCommit`
  tickets, then cancellation before activation compensates them exactly, while cancellation after
  activation uses proven release or quarantine. Delayed loser commands are stale idempotent
  no-ops. On both SQL providers, queue a rival for the last unit, let A commit the shared
  grant, and force B's append to lose. While A holds the lease, its original ticket and
  provider generation remain and the rival stays queued. After a host stops, verify adoption
  of a live reservation or exact compensation of a closed occurrence. If governance already
  transferred capacity, replay records one workflow release and preserves the successor ticket.
  [MG-064/065, DR-038, DR-AC-036] [Model and provider schedules](../../verification/tla/durable-resource-grant/README.md)
- **AC-528** *Host ceilings cannot be raised by authors* - Fixed root-parallel branches admit in
  authored order under `MaxConcurrentExecutionPathsPerInstance`; root `ForEach` uses the lower
  of host ceiling and optional node cap; DAG `MaxConcurrentNodes` remains separate and counts a
  started nonterminal child even while that child is parked in a workflow wait. [MG-060]
- **AC-529** *Trusted confirmation matrix is exact* - Live lexical ownership returns
  `NotConfirmable` for `PendingCommit`, `Held`, `ReviewMarked`, or `AmbiguousHeld`; first valid
  quarantine confirmation returns `Released`; retry returns `AlreadyConfirmed`; and normally
  released/unknown/purged tokens return `TokenNotFound`. Precedence is total: a confirmation ID
  bound to another token returns `ConfirmationConflict` before target-token state is evaluated;
  an ID already accepted for the same token or a token released by another accepted confirmation
  returns `AlreadyConfirmed` before live/unknown state evaluation. Normal-release/
  confirmation races serialize, tombstones survive the dedup window, and no successor token is
  released. [MG-064]
- **AC-530** *Resource-governance aggregate is atomic* - **[provider]** One configured partition
  serializes all pools, atomic requests, FIFO queueing, tickets, reviews, resize operations,
  confirmations, and tombstones. The four friend-only post-commit barriers deterministically stop
  after workflow pending obligation, governance reservation, workflow activation, and governance
  ownership confirmation with equal immutable owner/ticket facts; recovery leaves all requested
  pools reserved or none granted, never a partial/ghost/double grant. Current-state recovery
  uses only the latest record of the requested partition at its committed head. It preserves
  queue, ticket, quarantine, resize, confirmation and tombstone facts and rejects a damaged
  or missing current state when the available head establishes corruption (PR-017).
  Compare recovery with full replay on valid histories. Certify
  the indexed PostgreSQL head lookup and report experimental SQL Server document cost.
  Explicit full-history factory and append-batch guards reject null/gap/duplicate/reordered/version-mismatched or partial records.
  [MG-065, PR-017/024]
- **AC-531** *Pool management has no force release* - `ListAsync` and `GetAsync` return exact
  configured/reserved/debt/queue/review snapshots. `ResizeAsync` returns closed `Applied` for the
  first mutation and exact replay with a stored response. A legacy binding genuinely missing
  that response returns the historical `Applied` only when the validated latest full state is the poststate of that same operation and proves
  its original response; otherwise replay throws `InvalidOperationException` reporting the
  unavailable original response without append or mutation. Known changed intent returns
  `Conflict` with recorded/attempted facts and no mutation. Current reads and fresh operation
  IDs remain available. Public/advanced reflection contains no force-release member.
  Unknown `GetAsync`/`ResizeAsync` pool names fail with
  `ResourcePoolNotConfiguredException` / `WF-RESOURCE-POOL-NOT-CONFIGURED`; resize capacity must be
  positive and zero/negative throws `ArgumentOutOfRangeException`. Validation precedes operation-ID
  binding, append, grant, or mutation.
  [MG-064]
- **AC-532** *Outstanding lease diagnostics are discoverable* - Trusted
  `IDurableResourceLeaseDiagnostics` enumerates every queued/reserved/reconciliation-required or
  `LeaseLost` obligation, including crash-before-label cases, and token lookup correlates immutable
  workflow/scope/status/confirmation/pool/unit/review/provider-generation facts. Ordinary
  workflow handles expose none of these facts, and remote adapters own authorization/redaction.
  [MG-001/064]

- **AC-533** *Explicit optional host policy* — Null/omitted policy retains accepted instances and
  start bindings for the host lifetime with no retention timer. Factory parameter-order/range
  tests cover count, age and interval, including a valid one-tick interval. Equal copied policy
  values compose; any changed value/enabled state conflicts before service mutation. [MG-054]
- **AC-534** *Physical work is protected* — With and without throttles/pools, barriers hold
  root/branch/item attempts or callbacks alive after timeout/cancellation/termination. Count/age
  pressure never removes their units or releases physical slots early; waiting/delayed/joined
  accepted work stays protected. Fake time alone is not settlement. [MG-055]
- **AC-535** *Aborted start leaves no unreachable active unit* — Cancel the start token during
  the first physical step after `Init`, and separately throw after `Init` before acceptance.
  In both policy modes the owning lane fences to `Terminated` (or preserves prior terminality)
  before returning the original error, publishes no facade/key/handle, and eagerly releases all
  provisional records after physical settlement outside the retained budget. Test acceptance
  winning the race and a noncooperative body that remains protected. [MG-055]
- **AC-536** *Host-wide count and idle age retirement* — Across multiple definitions and equal
  settlement timestamps, fake-clock tests prove age-first then ordinal-oldest count retirement,
  no read/replay refresh, count enforcement at operation completion, non-overlapping idle sweeps,
  and no wall-clock-jump effect. Eligible data plateaus; protected/pinned records are accounted
  separately, with no claimed byte/RSS ceiling. [MG-056]
- **AC-537** *Every ownership store retires together* — Exercise nontrivial root state/output,
  failure payloads and event delivery, then prove runtime/facade/start/router-`accepted`/timer/
  notification/retention records retire together, no late callback republishes them, definitions
  remain installed, and no retired-ID/tombstone backlog replaces the removed data. [MG-056]
- **AC-538** *Queries and pre-existing waits pin coherent results* — Force read/retire and
  subscribe/recheck/terminal-notification/retire interleavings. Each admitted waiter obtains its
  detached success or typed terminal failure, releases once on result/error/local cancellation,
  and cannot hang. Other waiters/workflow state remain intact; returned detached values survive
  retirement and stale handles cannot root payloads. [MG-057]
- **AC-539** *Accepted start may be unobservable after count retirement* — Hold the caller
  between `Accepted` return and direct/helper output-wait admission; complete enough other jobs
  to retire its completed unit. The wait throws not-found for its old ID despite a proven step
  effect; replay of the expired key returns a fresh ID with `WasExisting = false` and can repeat
  the effect. No automatic safe-retry inference is permitted. [MG-057/058]
- **AC-540** *Key expiry and stale IDs linearize* — Barrier tests race compatible/incompatible
  replay, completion and retirement. While protected/retained/pinned, same intent returns the
  same ID and changed intent conflicts; actual retirement unbinds key/unit together. Reuse then
  creates one new ID. Old handles always fail for their old ID; existing retained type/definition
  mismatch behavior remains. Elapsed age alone never unbinds a key. [MG-058]
- **AC-541** *Published-consumer evidence is fresh* — Package-only Release experiments compare
  disabled and bounded resident hosts over at least 20 times the count budget, dropping caller
  copies but retaining sample handles. Separately report every ownership-store count, payload
  reachability, allocations, managed heap and process memory, idle expiry, key reuse and protected
  stuck-work exceptions. Diagnostic GC is experiment-only, not product behavior. Source/package
  hashes, closure, OS/runtime, inputs and commands are recorded. These acceptance results remain
  unclaimed until source/consumer gates execute. [MG-054–058, NF-031]
- **AC-542** *Internal abort telemetry is classified* — In both policy modes, a provisional
  abort records internal-abort/terminal-fence observations and eventual settlement cleanup,
  without counting an application termination command that no caller issued. Retirement emits
  best-effort internal eviction only after removal; metric labels contain no instance/key IDs.
  Sharing a termination primitive does not alter this classification. [MG-020, OB-026]

### Ephemeral host shutdown acceptance (source candidate under review)

- **AC-543** Exact seven-type surface, constructor restrictions, reserved singleton,
  child-scope identity, conflict-before-mutation, unchanged options/fingerprint. [PR-041]
- **AC-544** Exact timeout ticks/bounds, zero/infinite, validation/pre-cancel/disposal
  ordering; public no-effect versus already-cancelled hosted Stopping. [MG-069]
- **AC-545** Barrier-held ApplicationStopping before hosted stop: Closed rejects
  starts/replays/registrations but permits accepted live queries, commands and ingress;
  no cancellation is queued, including delayed callback notification. [MG-066]
- **AC-546** A caller waiting for an in-flight reservation rechecks admission
  when the same key becomes available and receives host-stopping if Closed won,
  without running Init or returning a replay or conflict. A queued pre-Init start
  rejects at Closed. Initialization admitted before Closed finishes its first step
  and returns Accepted during drain. Race acceptance with
  Stopping: only the still-unaccepted loser aborts, preserving original errors,
  immutable status and physical ownership in both policy modes. Include a Running
  pre-handle body and no close-caused host-stopping error after its effects. [MG-066]
- **AC-547** Natural completion and delay/timer/retry/grant attempts progress in Closed;
  Stopping seals producers and joins physical root/branch/item work, lanes, capacity
  transfers and sweeps. Force successor-before-release handoffs without false zero. [MG-067]
- **AC-548** Event delivery satisfies an accepted wait while Closed; a new output wait
  admitted in Closed pins its normal result, including when Stopping follows. Local
  wait cancellation is isolated; terminal notification/cleanup remain joined. [MG-066/067]
- **AC-549** Noncooperative physical work survives every finite observation without
  fabricated release; explicit DI/host/scoped dependency sentinels stay alive. [MG-068, NF-032]
- **AC-550** Blocking/throwing cancellation handlers, linked propagation and first
  CancelAsync ownership; independent observers progress, faults are contained and
  terminal fences actually settle. Diagnostic listeners cannot escape. [MG-068, OB-027]
- **AC-551** External candidate-package consumers prove ordered sequential Generic Host
  drainer and shared budget, concurrent-stop caveat, explicit-host owner and plain-DI
  submission gate. Pending initialized starts/handles drain before stop; Incomplete
  retains the real owner. RunAsync exception/final disposal and raw-disposal negatives
  are explicit. No friend/reflection or implementation source reference. [PR-041]
- **AC-552** After Completed reject live handle/query/wait/command/ingress operations
  before codec/DI/user/pin/timer/diagnostic/commit work, with original-ID precedence.
  Detached values/passive registered identity/cached result stay usable; cached stop
  never calls TimeProvider. An already-issued handle's completed MG-070 settlement
  receipt also remains available after correct owner disposal, with local token/proof
  checks only. No post-disposal engine-owned access. [MG-067/070, NF-032]
- **AC-553** Concurrent/repeated observers, cancellation/deadline/settlement precedence,
  later actual completion, sticky accounting fault and independent fresh roots; no
  retained observer/token/result history. [MG-068/069]
- **AC-554** Both retention modes, Closed's ordinary retirement races versus frozen
  Completed metadata, existing stuck-step diagnostics before stop, source-qualified
  migration/package status and required CI coverage/stress. No status-only stop proof.
  [MG-066–069, OB-027]

These are mandatory source/consumer criteria, not passes supplied by Markdown.
Tests use explicit barriers/notifications and fake clocks; an unfiltered expected-red
state cannot be checkpointed. Contract/canonical approval grants no test execution credit.

## Native publishing assessment (AC-555–562)

- **AC-555** The same ordinary external public consumer and exact candidate packages
  execute on Windows Server 2025 x64 and native Ubuntu 24.04 LTS x64, in the three
  SDK-default flavors. Four separately identified JSON-reflection-enabled extras
  cannot replace defaults and are at most conditional. Record effective properties,
  precise early public errors and exceptions, including misleading type rejection.
- **AC-556** Every discovery/final diagnostic occurrence has an exact identity, count,
  assembly/member/location, affected scenarios, disposition and evidence. The gate
  rejects dropped, changed or unclassified findings, broad suppression and unsupported
  claims. IL2026/IL3050 remain visible in switch-enabled cells. [NF-033]
- **AC-557** AOT-01/02/03/15 execute named DI steps with reference and value input/state/
  output, ReplaceState, detached observations and exact ordinal strong values. No
  private access, ProjectReference, lambda-step substitution or report-codec shortcut.
- **AC-558** AOT-04/05/06/07/16 prove observer-local cancellation, actual asynchronous
  workflow cancellation and settlement, initialized starts draining in Closed, new
  start refusal, Incomplete retention, Completed-before-disposal and independent DI
  roots/scopes/external sentinels. No logical-status-only or synchronous-token proof.
- **AC-559** AOT-08/09/10/11 execute eligible retry with stable operation ID/attempts,
  bounded root Parallel and finite ForEach, ordered typed results/failure coordinates,
  lower node/host admission bound and one replacement-state merge. Use real barriers.
- **AC-560** AOT-12/13/14 retain exact public registration/runtime failure families for
  declared app converters, cyclic values and the 256 KiB limit. Both untrimmed JIT
  controls must match current normative expectations, not merely fail like AOT.
- **AC-561** Each artifact retains package/assets/lock/source/input and native/runtime
  closure identities. All sixteen scenario IDs remain present, with causal failures
  or blocked rows. No missing native environment, unexpected mismatch or invalid JIT
  baseline is a completed green assessment; unsupported is not compatible. [NF-033]
- **AC-562** Executable equivalent workloads retain three warm-ups and twenty measured
  interleaved fresh-process samples per flavor, startup and cumulative process CPU,
  peak/quiescent working set/RSS and distinct Windows private-commit/Linux private-
  resident bytes, managed estimates and last-GC heap/counts. Sample with real owners
  retained after physical join, disclose phases/units/unavailable data, avoid forced
  GC or cold-cache/performance claims, and negatively test the report/diagnostic gate.

These are research evidence obligations, not a product Native AOT support promise.
Product remediation requires a separately reviewed amendment; fixed codec is unchanged.

## Bounded fanout and typed DAG (AC-6xx)

- **AC-601** *Finite item snapshot* — A pure root `ForEach` selector may be evaluated more than
  once before one fixed-codec snapshot commit, produces stable index-ordered descriptors, and
  exceeding positive `MaxItems` fails before partial admission. Durable restart reuses the
  committed snapshot; an empty snapshot produces one merge commit from an empty list even if
  pure evaluation repeats. [CP-011/014]
- **AC-602** *ForEach WhenAll* — Parent continues only after every item is terminal; if all
  succeed, one ordered result merge commits; if any fails, the merge is skipped and the scope
  fails after all success/failure outcomes, aggregating multiple causes by item index. [CP-012]
- **AC-603** *ForEach bounded admission* — Optional node `MaxConcurrency` composes as the lower
  value with the host execution-path ceiling and remains enforced after durable restart. Only
  one unfenced attempt owns instance commit authority; a token-ignoring fenced body may overlap
  physically without committing. [CP-013/014]
- **AC-604** *ForEach WhenAllOutcomes* — Ordered closed success/failure outcomes produce one
  replacement-state commit; pure merge evaluation may repeat, a following `If` makes the
  business decision, and no sibling item is cancelled merely for failure. Ancestor cancellation/
  deadline suppresses merge. [CP-012]
- **AC-605** *Nested fanout rejected* — Root `Parallel` and root `ForEach` compile in both
  modes; nested `Parallel`/`ForEach` are absent from nested, branch, item, and leased builders,
  and a hand-built nested occurrence fails validation.
  [CP-010/032]
- **AC-606** *Typed DAG diamond maps direct outputs* — Given `A -> {B,C} -> D`, every node uses
  one typed durable workflow reference; D starts once only after B/C successful outputs commit,
  and its pure projector may reevaluate before one fixed-codec mapped-input commit while seeing
  only run input plus declared direct outputs, never private child state.
  [CP-021/022/026]
- **AC-607** *DAG structural build and opaque mapping failures are distinct* — `Build` returns
  accumulated diagnostics for cycles, duplicate node/edges, self/foreign references, and missing/
  duplicate `MapInput`. Typed APIs make wrong/resultless output use compile-impossible. An
  undeclared/non-direct/foreign output access hidden in mapper code fails during mapping as
  `DAG_INPUT_MAPPING_INVALID` before mapped-input commit or child start; dependants block while
  independent nodes remain valid and continue. [CP-021/022]
- **AC-608** *DAG node identity survives restart* — **[provider]** One node occurrence creates
  at most one child instance; mapped input, lineage, ready/blocked state, and successful output
  handoff survive host replacement. [CP-022/023/024]
- **AC-609** *DAG node ceiling survives restart* — **[provider]** `MaxConcurrentNodes` bounds
  admitted child instances independently from workflow fiber and resource limits before and
  after restart; every started nonterminal child, including one parked in a workflow wait,
  continues to count until terminal. [CP-025]
- **AC-610** *Concurrent dependency completion starts once* — Racing child completions commit
  one ready/start transition for their dependent; caller code never pumps ready/completed sets.
  [CP-024]
- **AC-611** *DAG failure closure is stable* — Child failed/timed-out/terminated/cancelled-
  outside-DAG-cancel maps to stable node `Failed` codes; transitive nodes become
  `DependencyBlocked`, independent nodes continue, and a non-cancel-request run becomes
  `Failed`. [CP-024]
- **AC-612** *No public child orchestration leak* — DAG execution works through internal
  child-start/join records while public assemblies and positive compile fixtures contain no
  `RunChild` or `RunChildren` member. [CP-023]
- **AC-613** *Unified outbox carries internal DAG starts* — Internal child-start and other
  runtime-owned records coexist in one outbox without exposing child start or workflow
  publication as authoring API.
  [DU-033, CP-023]
- **AC-614** *DAG lineage queries* — `RootInstanceId`/`ParentInstanceId` navigation links a DAG
  run to node child instances without exposing their private business state. [CP-023/024]

AC-613 and AC-614 remain mandatory first-release criteria. Phase 0 guards preserve the public
boundary and required ownership/absence rules; executable unified-outbox and lineage integration
verification may turn green in later durable/DAG/provider implementation slices, but it MUST pass
before first release. This schedules the executable verification and does not defer or weaken
either criterion.

- **AC-615** *Resultless DAG node composes* — A resultless durable node produces non-generic
  `DagNodeRef`, can satisfy `DependsOn`, exposes no output, and cannot be passed to `OutputOf`.
  [CP-021/026]
- **AC-616** *DAG cancellation is complete* — Request prevents new admission, marks pending/
  ready nodes `Cancelled`, running nodes/children `CancellationRequested`, preserves
  `DependencyBlocked`, and commits run `Cancelled` only after running children terminate.
  [CP-028]
- **AC-617** *DAG snapshots are complete and ordered* — Every terminal snapshot contains every
  node in authored ordinal with dependency, child, input fingerprint, output availability,
  timestamps, and failure fields; ready ties use the same ordinal. [CP-027]
- **AC-618** *DAG terminal wait is reactive* — `DagRunHandle.WaitForTerminalAsync` observes a
  terminal commit before/during/after notification registration through subscribe/recheck,
  returns one authoritative terminal snapshot without polling, or throws `DagRunFaultedException`
  when recheck observes an integrity-fault checkpoint. At capacity, a denied registration or renewal
  triggers one shared authoritative read. Pending public peers receive `DagObserverCapacityException`.
  A fault reconciled before recheck is not
  reported; a barrier test holds the waiter across both commits. Caller cancellation cancels only
  the local wait rather than the DAG or children. Fault status derivation and stored-input
  verification are exercised after a real process restart. [CR-016, MG-005]

### Durable DAG implementation status

The [DAG tasks](../../openspec/changes/admit-durable-dag-run-progression/tasks.md) record completion
through 3.2, and [Task 8.6](../../openspec/changes/reshape-developer-facing-interfaces/tasks.md) covers
the [public run handles](../../src/OrcaCore.Dag/DagFacade.cs). The
[qualification report](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-3-1-final-qualification.md)
identifies the exact checkout and scenarios tested. Release qualification of the current branch remains separate.

<details>
<summary>Historical approval record — implementation status at the time of review</summary>

<!-- dag-run-contract-proposal:start -->
#### Approved durable DAG run contract; source pending (2026-10-05)

AC-608–618: retain all Section-8 compiled exits. DG-P01–13 adds real-storage crash/fence/claim/null/notification tests, not acceptance credit or a waiver/expected-red change.

Full exact independently approved contract: [Task 1.1 RC-3](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-3-remediation-2026-10-05.md), with its exact API catalog. Earlier contract links below are rejected history. Approved RC-3 checkpoint e6802a3 / evidence 578593e; source pending. The four-block canonical transition is independently approved and checkpointed at 1770b2b, evidence 18bf865, activation 89e3b18. Source/provider slices remain independently reviewed and incomplete.

Rejected RC-1 predecessor (resolved lease parts retained by RC-3): Dag.Hosting owns admission/mapping coordination; Durable.Hosting owns bridge-only lease access and role-free committed child-join/cancel coordination. Provider FIFO grants one bounded mutation turn (5s lease, 15s absolute cap), then release before idle/child/capacity waits. New arrivals cannot starve prior joins/cancellation. Expired boot-host observer hints have bounded cleanup; compact changed-node events retain one current full checkpoint, not a full snapshot per event. The earlier linked contract is the rejected predecessor; the superseded rejected contract/API catalog was [RC-1 remediation](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-1-remediation-2026-10-04.md). No source, canonical sync or new friend is claimed.

Rejected RC-2 refinement (2026-10-05; superseded by RC-3 below): read/decode/evaluate/normalize immutable inputs outside all lease turns; retain one physical evaluation per node/host and completed receipts across unrelated version conflicts/capacity deferral. Short commit turns only recheck and append. No mapper time budget or expiry failure exists. Exact operational pressure/gauges, provider production/test clocks, same-host FIFO outcomes, explicit captured host-limit parameter, reachable DAG-role cancellation and StartAuthorized-only persisted state were in the rejected RC-2 successor. DG-P19–21 require real-storage evidence before source approval.
RC-3 approved contract (2026-10-05; source pending): MaxConcurrentNodes remains ONLY the PER-RUN child/start-intent ceiling, never a host-global mapper pool. The distinct internal DagEvaluationParallelismPerRun=1 uses dedicated isolated run lanes and fair round-robin dispatch; a stuck mapper retains its own lane, not another run's permit. Evaluate only the lowest Ready ordinal in the free child window, zero look-ahead, one evaluation OR receipt/run/host; successful admission rechecks authored order under the fence, never mapper-completion order. Cross-host evaluation duplicates are allowed one/run/boot host. A newly Ready lower node invalidates a higher speculative receipt to avoid single-host order deadlock; capacity/time/unrelated versions do not. Non-success joins transitively block descendants. Ready hints ack bounded local wake acceptance before mapping and continuous wrapping discovery recovers acked/lost/poisoned hints. DG-P22–24 require real-storage ordering, isolation and wake/death evidence later, not current acceptance credit. Docs 08 CP-025/027, doc 12 AC-609/611/617 and doc 17's distinct-limit taxonomy keep their existing obligations. No mapper exactly-once promise, new option or friend is introduced. The four reviewed blocks are canonical at 1770b2b; this first uncommitted source slice implements typed stream identity only, not run persistence, mapping, pumps or the durable bridge.

Transition addendum: [1.3/1.4 P3 dispositions](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-3-1-4-rc-3-transition-addendum-2026-10-05.md). Mapping may be evaluated once per run/boot host on competing hosts and after the named precommit invalidation; no exactly-once mapper invocation is promised.

<!-- dag-run-contract-proposal:end -->

</details>

## Ephemeral native support (AC-563–574; source-qualified, release pending)

- **AC-563** NS-01: Static role-registration → metadata → authoring bootstrap is reachable before definition construction, without DI/provider/step resolution or admission; fresh-process missing-install and original JIT missing-engine controls are actionable. [NF-034]

- **AC-564** NS-02: One context is process-wide across providers, repeats without reconstruction and owns no provider/scope. NS-02a/b reject the baked enum policy and handwritten renamed-property context despite default options; NS-02c proves valid retry and original numeric/member encoding. [NF-034] Supplemental NS-02d rejects explicit context converter settings naming the accessible product factory, before publication/seal/work, with valid default-context retry.

- **AC-565** NS-03: First successful or failed workflow type/codec lookup seals Generated or legacy Reflection mode; late first registration conflicts, same-type generated registration remains idempotent, and no public reset exists. [NF-034]

- **AC-566** NS-04: Barrier-controlled registration/first-use/concurrent-registration races publish an entire context or explicitly reject; reentrant configuration fails without deadlock, partial publication or reflection fallback. [NF-034]

- **AC-567** NS-05: Throwing constructors/invalid options publish nothing and preserve their cause and retry before first use; both codec copies share one authoritative registration and seal. [NF-034]

- **AC-568** NS-06: Exact codec bytes, fingerprints and detached values agree on common admitted shapes, with strong values, ordered collections and failure trees. Mandatory NS-06a–f cover root/nested omitted/present F1 rejection, byte-stable positional/mutable/constructor-bound controls and rejection of unstable conditional omission, metadata-only classification and unused excluded context roots. [NF-034] Supplemental NS-06g–h cover all eleven strong-string types through ordinary external Metadata/Default root/nested/collection contracts, literal bytes/value/fingerprint parity, the exact public factory and unsupported direct requests without registration/seal effects.

- **AC-569** NS-07: Missing root/transitive metadata produces SFE-TYPE-003 and the existing Build/TryBuild result/exception shapes with exact root/missing type/context/remedy; no user step, admission, start-key binding or commit occurs. Unsupported shapes retain SFE-TYPE-002. [NF-034]

- **AC-570** NS-08: Dynamic unknown values, app converters, serialization-only or P3 contexts, the F1 shape, cycles/unapproved polymorphism/inaccessible members, forbidden collections and oversized values reject before commit/event consumption, leaving accepted instances and waits intact. [NF-034]

- **AC-571** NS-09: Reference/struct/nullable/enum state and output execute named/delegate steps, queries, selectors/snapshots/merges through closed typed operations without runtime-only generic code or reflective property/hidden-constructor dispatch. NS-09a preserves StepExecutionThrottle.For<TStep> capacity-first and exact-step behavior for concrete/inherited/invalid types and annotated generic wrappers, with only the approved Interfaces parameter annotation and no IL2090. [NF-034]

- **AC-572** NS-10: Under the approved 2026-10-27 bounded public recipe, typed inbound construction/materialization and StepResult.WaitForEvent parking/cancellation/join, timer/retry and transient-pool grant callbacks, root Parallel and bounded ForEach preserve ordering, physical ownership and failure aggregation in each native artifact. Live event delivery/resumption and outgoing publishing are not public ephemeral exports and receive no native credit; internal event regressions remain required without substituting for public-package execution. NS-07/08/11 prove public value rejection and retained-instance state without a public delivery claim. No original AOT assertion or NS group is removed. [NF-034]

- **AC-573** NS-11: Generated metadata preserves retention/pins/key expiry, Closed drain, atomic acceptance/abort at Stopping, truthful Incomplete, physical settlement/Completed and no post-Completed user/DI/commit work. [NF-034]

- **AC-574** NS-12: The exact metadata API compiles from package OrcaCore without an internal bridge or extra public API; fresh-process/package bootstrap and multiple-provider controls pass. CI uses dotnet test, all six native cells retain original AOT-01–16 assertions, exact package/source identities and individual diagnostic accounting. No support badge or broader package claim precedes independent native qualification. [NF-034]

These are mandatory source/package/native regression assertions. Markdown, a green
contract lane or the original unsupported assessment supplies no execution credit.

## Issue #16 original failure and settlement (contract approved; implementation pending)

- **AC-619** FS-01: Thrown root IOException / InvalidDataException. Exact InnerException identity/type/message/stack; WF-STEP-UNHANDLED; real authored/occurrence provenance. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-620** FS-02: OrcaCore throw and explicit StepResult.Failed. Original supplied object, stable existing code, captured type; no normalization wrapper exposed. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-621** FS-03: Engine invocation wrapper vs user-thrown TargetInvocationException. Unwrap only an owned engine wrapper; preserve a user-thrown wrapper itself; DI/merge/codec boundaries gain no live original promise. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-622** FS-04: Retry final attempt, equal errors and repeated sites. Only the actual final failure object; equal text/path never aliases an earlier attempt. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-623** FS-05: Root/branch/item timeout, cancel, terminate and late exception. Logical output finishes earlier; late error cannot overwrite elected failure/original slot. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-624** FS-06: Single branch/item propagation and true aggregate. Single original retained; SFE-JOIN-FAILED has no invented live inner; real causes keep authored/item order and type. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-625** FS-07: WhenAllOutcomes successful recovery. Only detached failure data crosses merge; obsolete originals released. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-626** FS-08: Null-type legacy and typed v2 codec. Exact old five-field bytes; exact ordered seven-field v2, mixed recursive graphs; no exception serialization/type resolution. Include deterministic durable thrown-non-OrcaCore stored-byte parity to base 0a8e375 through InMemory and provider certification. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-627** FS-09: Malformed wire and message edge controls. Unknown/duplicate/missing/wrong-type/version/type/provenance reject; nonblank messages verbatim and blank fallback exact. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-628** FS-10: Terminal/physical separation under retention off and bounded count. Output timeout/termination does not settle a blocked root/branch/item body or callback. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-629** FS-11: Nonterminal idle zero and terminal handoff. Event/delay/retry/lease/commit continuations cannot give premature or reversible success. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-630** FS-12: Multiple observers and local cancellation. One observer cancels without workflow/other-receipt cancellation, payload pin or host owner. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-631** FS-13: Subscribe/recheck and final notification race. No polling, no missed wakeup and exactly one observer completion. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-632** FS-14: Count/age retirement and expired-key replacement. Old receipt succeeds without payload/tombstone retention; normal old operations remain original-ID not-found. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-633** FS-15: Original reference retirement/release. Engine releases originals; caller-held wrapper remains valid; weak-reference test avoids a definition/caller capture. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-634** FS-16: Closed/Stopping/Completed and correct owner disposal. Draining allowed; passive receipt never blocks host join, invokes dependencies or creates work; completed fast path passive. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-635** FS-17: Provisional cancellation/exception after Init, in both policy modes. No invented handle or per-start receipt; abort remains terminal-fenced and host-owned until physical return. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-636** FS-18: Resultless/resultful, pre-cancel and durable. Inherited one method; token first; NotSupported with zero provider/DI calls; existing durable output/failure unchanged. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-637** FS-19: Fresh public-package application resource owner. Keep resources through output/local cancellation; release after receipt; retain without handle unless step/external/host owner proves settlement. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

- **AC-638** FS-20: Six native profiles with unchanged old journeys plus new witnesses. Actual jobs and aggregate run, package/source identities agree, legacy/v2/type/original/settlement controls succeed, no private rooting or reflection switch. Every native cell asserts ExceptionType text equals JIT for the same error types. [CR-014/016, MG-070/071, CP-033, PR-042, NF-035]

Each assertion remains a source/package/native obligation, with both retention modes where applicable. This transition supplies no runtime acceptance credit.

## Runtime concurrency and identity acceptance (AC-322–327)

- **AC-322** *Position-only fencing* — **[provider, advanced]** Two independently constructed stores sharing one database/schema reject the stale host after yield and fiber-failure checkpoint commits; the winning position and lineage survive. [DU-013a, PR-024a]
- **AC-323** *Coherent publication* — **[provider, advanced]** Deterministic competing-host commits between checkpoint/tail reads and after tail capture produce one logical outbound event, with no stale checkpoint publication. [DR-012a]
- **AC-324** *Integrity quarantine* — Identical unreconciled positions quarantine with an offending-event diagnostic; a conflicted park reloads; cancellation remains authoritative; rearm without repair parks again while preserving checkpoint and bad tail. [DR-012a]
- **AC-325** *Absolute deadline election* — Controlled-clock root/branch/item cases cover before/at/after deadline, early/delayed timers, wrapper failure and election-to-notification delay. An elected winner remains stable and losing work keeps physical ownership until settlement. [CR-018]
- **AC-326** *Structural identity* — Both workflow modes distinguish field punctuation, null/absent/named outcomes and accepted Unicode code units; cultures cannot change schema ordering. Normalized equivalent host profiles are idempotent and all behavior-affecting conflicts reject before service mutation. [CR-004a, PR-040]
- **AC-327** *Measured qualification boundaries* — Long-loop evidence at small/default command budgets counts added facts, serialized bytes and commit boundaries. Evidence records the exact source, compiled scope and actual results without claiming untested migration, mixed-version, process-crash or storage-scale guarantees. [DU-013a, PR-024a]

- **AC-328** A lossy private setter, transforming setter or constructor, or conditionally omitted value is rejected when its declared decode and re-encoding changes the submitted bytes. Exercise durable starts, ephemeral detached state, DAG run and mapped inputs and public event materialization. Verify the owning failure, absence of invalid state/start-key mutation, positive detached values and preserved DAG reopen classifications. [CR-005b, CP-021a, PR-016]

## E06 ephemeral continuation ownership acceptance (2026-11-27)

- **AC-639** Structural/dynamic and typed/payloadless resumed events retain nullable cause, descriptor/version, event/correlation identity, UTC occurrence and fixed-codec payload until first admitted consumption. A changed cause on a repeated internal per-target event reports conflict while an exact repeat remains duplicate; neither consumes its successor. [EV-022; workflow-contracts; ephemeral-continuation-ownership]
- **AC-640** A precommit Delay continuation fault releases only speculative waits/reservations/timers before graph rewind. Retry retains an unaffected parked sibling's exact identity/deadline; old captured delays cannot fire a replacement early. E04's exact off-lane resource authority remains governed independently. [EV-050a; ephemeral-continuation-ownership]
- **AC-641** A committed timeout never restores its old event arm or reservation after a later fault/cancellation. Completed step/child/merge state is selected once; a later structural fault publishes the owning failure without replay. Generic precommit rollback remains retryable, and all work reaches observed settlement. [EV-050a; EV-051; ephemeral-continuation-ownership]
- **AC-642** Internal manual dispatch cancellation before delegate entry leaves two same-time due timers claimable. After accepted entry, local observer cancellation cannot cancel the actual body, replay a completed timer or strand a later unprocessed claim; subsequent dispatch completes each timer once. Instance and host cancellation retain their authority. [EV-050a; ephemeral-continuation-ownership]

## D01 durable resumed metadata acceptance (2026-11-28)

- **AC-643** Structural/dynamic typed/payloadless active/buffered schedules with null/present cause retain independently chosen event/correlation/version, original UTC occurrence/cause and fixed-codec payload through actual first-body capture, matched-tail and materialized-zero-tail checkpoints. Fact and command identities/times stay distinct. [DR-062]
- **AC-644** A cold process resumes an otherwise undeclared dynamic typed descriptor and rejects a distinct JSON-compatible nominal payload type with the same wire header before codec. Payloadless typed bytes, absent legacy dynamic proof, malformed/unknown tokens and authored-proof conflict fail closed; structural legacy exact-descriptor and no-payload/kernel controls remain. Nominal type rename/assembly compatibility and wire identity are qualified separately. [DR-063]
- **AC-645** Entered-body failures with zero/positive backoff consume exactly once; inspect journal and reloaded pending state before timer firing, then verify null retry context, stable StepOperationId and next ordinal. Delay/admission/throttle controls retain the resume before eligible consumption; stale/repeated input cannot consume its successor. [DR-064]
- **AC-646** Actual pre-change codec/provider JSON bytes, positive/negative source controls, exact no-skip/nonzero names and four real PostgreSQL/SQL Server cold-process schedules accompany the tested source/API/package cut. No old-reader/rolling/rename/native/hosted/external approval claim follows from an unexecuted lane or same-session agent review. [DR-065]

## Execution ownership acceptance

- **AC-647** Hold a one-attempt invocation across duplicate wakes and key replay. Require
  one body, one correct outcome, unrelated progress and no poison or budget charge.
- **AC-648** [provider] Pause A, transfer at the same version to B, resume A and reject stale writes,
  releases and receipts for B. Reverse the order and retain A's earlier committed result.
  Repeat across both relational stores, restart, restore and backward clock movement.
- **AC-649** Cancel at time 4, expire the step at 5 and the workflow at 6. Check live
  rollback, takeover, terminal election during cleanup and physical settlement separately.
  Repeat with prior final failure, scheduled retry, no deadline and forced termination.
- **AC-650** [provider] Inject loss before and after dispatch, effects, result, receipt and publication.
  Crash after authorization before entry and expire the attempt or withhold protected
  evidence. Zero invocations are possible. Compare live, paused and dead workers, protected
  quarantine and late exact returns.
- **AC-651** [provider] Race cold FIFO grant with stop and deadline in both orders. Reject stale timer
  reschedule, claim acknowledgements and releases. Check early wake and sealed shutdown.
- **AC-652** [provider] Prove grant, control and wake checks with failing negative controls. Run the
  provider, public, package and load matrix in the ownership verification requirement.

- **AC-653** Commit a retry at time 4, eligible at 5, restart and wait for capacity until
  time 20. With a three-unit budget no deadline exists before admission. The deadline is 23.
  Skew local clocks and verify provider time decides durable admission and expiry.

## Typed events and worker eligibility

- **AC-654** Both modes reject input/state role swaps, same-shaped nominal substitutions, changed nested fields and incompatible staged duplicates. Generated and reflection fixtures agree on canonical schema bytes. [CR-080]
- **AC-655** A losing catalog batch, interrupted install and stale incarnation cannot expose partial handles or decode incompatible state, including a completed workflow, DAG child and rollover. Repeat with two independent hosts and real stores. [DU-080, PR-080]
- **AC-656** Static and dynamic wire mismatches and changed input schema with equal bytes fail before use. Identical redelivery wins over changed target state. Preserve signal-only access denial and missing metadata controls. [CR-080, EV-071]
- **AC-657** A worker with only v1 polls first. Verify v2 pending start, cold continuation, inbox and publication survive and an eligible worker completes once. A corrupt publication still fails independently. [DU-081]
- **AC-658** Prove eligible progress with a long unsupported prefix, a batch of one, an expired owner, and a renamed dynamic reader. Hold an owner beyond the poison threshold. Verify no penalty for contention or absence and no stale release. [DR-080, OB-090]
- **AC-659** Control-only hosts preserve deadlines, cancellation, wake, exact release and ambiguous reservations across loss. Verify DAG child control and addressed coordinator separation. Ephemeral loses no sibling on failed local readiness. [DR-080]
- **AC-660** Verify four parked shared recipients and an excluded fifth, both sides of Init including failure and crash, buffered DefinitionFanout, exact invoice exclusivity and an early reply. [EV-070/071]
- **AC-661** One acceptance routes a pending exclusive reply and independent observers. Redelivery never recaptures membership. Verify overlapping declarations, full targets, empty audiences, changed envelopes and no partial acceptance. [EV-071]
- **AC-662** Both engines preserve ordered concrete family payloads, one-use access, cause and deadline. Reject forged descriptors. Race cancellation, timeout and duplicate delivery. Test Durable cold rollover. With one long-lived local consumer, settle 4097 events in sequence and admit an unrelated event. Check unresolved protection, bounded deduplication and coordinated eviction followed by fresh admission. [EV-072, DR-081]
- **AC-663** A reader spanning a match sees the complete prior family wait or consistent successor status, never a fabricated contract, correlation or missing wait. [MG-080]
- **AC-664** Verify the exact authoring surface, generated reader closure, real broker redelivery through an application adapter, missing dispatcher mapping and independent recipient failure without adding broker dependencies. [EV-060, DR-080, document 17]

## Event dead-letter recovery

- **AC-665** Verify independent copies, unbound early reply, pre-Init fanout, missing reader and contention, bounded failure, successful sibling, failure after committed consumption, broker duplicate and Ephemeral isolation. [DU-082, EV-073]
- **AC-666** Race a redrive against a new subscriber, full target, timeout, cancellation, rollover, terminal cleanup and a later wait with the same correlation. Prove original WaitId capture, no-next-wait cleanup, single capacity release, shared subscription survival and no retargeting across crash. [PR-081]
- **AC-667** Race two operators, repeat after lost acknowledgement and reject changed key reuse, stale authority, old incarnation and obsolete generations. Race unbound closure with binding, reject old generation-blind writes and crash either side of the commit. Repeated poison opens a distinct episode. [MG-082, PR-081]
- **AC-668** Reconcile an uncertain external send, block unproven repeat effects and destination changes, then dispatch a safe original publication after producer completion. Exercise delayed old senders, expired proof, mapping change after scheduling and manual/automatic retry exhaustion across restart. Preserve EventId and exclude internal work. [PR-081, DU-083]
- **AC-669** Verify bounded scope-safe paging, denied access, permission revocation before retry, payload redaction, audit integrity and separate backlog metrics. No operator commands on public handles or Ephemeral. [MG-081, OB-091]
- **AC-670** Resolve a failed sibling with another still pending, race purge with redrive and verify retention, duplicate decisions and audit across provider restart and cutover at each supported tier. [DU-082, PR-081]

## Protected lifecycle acceptance

- **AC-671** Compare one worker with replacement and restart at zero backoff and timer retry. Inject trusted rejection, full rollback, an escaped independent send and lost commit acknowledgement with equal error and eventual business result. Verify identical evidence gives identical disposition regardless of placement. A clean case drains automatically. An uncertain case retains the original group until confirmed. Exercise a suspended remote body with a resource-only fence. Reject redispatch until return or proven death. Test accepted submission through both completed and dynamic wait returns, restart, terminal validation, invalid reports and interruption before validation. Include a pure wait. Require negative controls for proof substitution and missing capability. [CR-081, DR-082, #77, #128]
- **AC-672** Block the governance writer at a throwing first predicate under a two-pool lease. Observe no terminal result, timestamp, downstream notice or step entry. Restart after election and after release. Verify one original authored failure, no elected predicate replay, exact release and zero residual reservations in isolation. Repeat after earlier ambiguity and before acquisition with their distinct dispositions. Race a later deadline against blocked root and branch failures. Preserve an elected root failure and let the deadline suppress an unelected branch merge. [MG-083, DU-084, #139]
- **AC-673** Gate admission and parent entry with competing workers. Record intent, workflow version, receipt or quarantine version, token and every ticket before consumption. Prove definite release or committed quarantine on separate schedules. Reject late transfer, duplicate business effect or duplicate release. Require one entry in uninterrupted success. Permit authorized non-overlapping retries after timeout with the same StepOperationId and original group. Verify one posting receipt in both schedules. Race immediate FIFO promotion and lost replies. Race two tokens for one confirmation ID in both orders, including a crash before acceptance, a fresh request for the loser and interruption after release before tombstone. No scanner may invent confirmation. [PR-082, #138]
- **AC-674** Exercise both joins with blocked branches and items, one path and a separate one-slot test. Preserve a single failure directly and aggregate multiple failures in authored order for WhenAll. Compare WhenAllOutcomes with reverse completion. During takeover with two slots let B return and C start while A remains blocked. Keep the join pending. Prove slot conservation, ordered outcomes, ancestor suppression, no automatic sibling cancellation, no dependent reacquisition before confirmed release and no rollover across outstanding obligations. Confirm on both sides of registration and restart. Prove atomic child notice, node limit accounting and idempotent DAG join. [CP-034]
- **AC-675** Race cancellation, termination and deadline before and after final election. Interrupt each settlement commit. Inject partial or conflicting evidence, stale same-version owners, delayed returns and repair during pending failure. Prove no invented winner, no hot loop, bounded diagnostics, audit, surviving wakes and recovery on restored valid evidence. Recover after repeated pre-write timeouts with intact ownership and no receipt. Keep contradictions blocked. Restore backups immediately before and after release. Reject old writers, late old-store receipts and substituted incarnations on each relational provider. [DR-082, MG-083, OB-092, PR-082]

## Continuation scheduling and DAG projection recovery

- **AC-676** Exercise the same delayed retry and zero-delay admission through ordinary and recovered paths with a blocked sibling and a free slot. Assert entry before sibling release when eligible, one winning result, exact physical attempt sequence and identity, and no entry after an expired deadline or winning cancellation.
- **AC-677** Saturate and release the worker budget with duplicate keys, a hot key, recovery and unrelated work. Assert bounded prefetch, fairness, no unresolved unowned claims, unchanged business failure budgets for scheduling and serviceable controls through stop and shutdown.
- **AC-678** With a healthy owner, lose, duplicate and flood local signals. Assert no extra entry or delivery acknowledgement due solely to a wake. Separately crash before and after possible physical entry. Require compatible takeover without peer connectivity. For permitted recovery redispatch preserve the operation, ordinal, deadline and failure budget, require a fresh physical identity and CR-081 protection, reject stale commits and permit at most one winning outcome. Keep independent-instance progress and the existing Ephemeral and DAG controls.
- **AC-679** Compare a fold of complete v1 run histories against canonical checkpoint bytes and all node fields. Include multiple records per operation, missing middle and suffix, operation mismatch, unsupported records, nullable outputs, cancellation and integrity faults. Reject unverifiable inputs without business calls or writes.
- **AC-680** Damage the materialization while retaining trusted independent anchors. Compare verification and explicit isolated apply. Race an old plan with a newer head and a live turn. Interrupt replacement and lose an acknowledgement. Require whole old or verified new state, idempotent retry, unchanged operational evidence and no new work.
- **AC-681** Resume waiting, joining, cancelling and terminal runs after reconstruction. Preserve exact prior operation receipts, reject stale writes and compare all child identities and effect counts. Certify SQL restarts on each relational provider and process-local equivalence for InMemory.

## Durable continuation grouping and operating policy

- **AC-682** Verify public option declarations, default and custom effective limits, immediate rejection with no partial registration, immutable copy, repeated registration, arithmetic extremes, documented examples and package compatibility.
- **AC-683** Verify both budgets under competing hosted and one-shot calls, source rotation, seven blocked workers, a blocked two-row fallback with a free peer, a hot key, sparse peers, no extras, one worker, one record per read, failed handoff, malformed and oversize returns, controls and drain.
- **AC-684** Certify eligible head selection, fair extra rounds, clock and binding filters, older requests, matching, missing and conflicting targets, mixed-version cutover, wrapper fallback, partial settlement, conditional reclaim, concurrent callers, mixed-host contention and other outbox lanes in each provider at its supported tier.
- **AC-685** Verify the shared outcome under segment yield, poison, retry, timeout, cancellation, terminal cleanup, stale completion, lost replies and host loss. Require a durable successor or recoverable attempt, preserved protected obligations and at most one winning result. Include relational restart and equivalent same-store InMemory contention.
- **AC-686** Compare identical workloads with and without grouping. Confirm actual path selection, bounds, correctness and fairness before interpreting per-provider SQL, CPU, allocation, lease and entry-delay measurements. Keep local comparisons separate from release qualification.
- **AC-687** Compile public defaults and overrides. Verify bounds, immutable equality, conflicts, no partial registration, role isolation, startup, package ownership and XML.
- **AC-688** Verify independent scheduling, competing sources, smaller caller bounds, failure backoff, stop, drain, cleanup and preserved recovery with a controlled clock.
- **AC-689** Verify actual inline, resumed, shared and single-command follow-up limits. Verify exhaustion before first admission, safe paced retry and progress once admission fits. Cover cooperative overrun, cancellation and protected obligations.
- **AC-690** Verify provider-authoritative failure dates and due checks with opposite host clock skew, retained signals and recovered visits, durable failure counts, cap, replacement with conflicting settings, grouped outcomes, poison, resets and independent retry domains.
- **AC-691** Verify every claim lane, provider time and precision, loss, replacement, stale settlement, defaults and mixed hosts on all three providers at their supported tiers.
- **AC-692** Verify periodic observations, maintenance cadence, explicit query override, threshold diagnostics and absence of threshold-driven state changes.

## Workflow storage and conversion

- **AC-693** Hold instance A after an existing or missing-key acquisition, then commit disjoint B before release using independent server connections. Repeat with same keys, canonical collisions, start conflicts, absent and installed disjoint wait bindings, takeover, cancellation, deadline and a DAG/workflow race. Repeat pool queries with unchanged revision, mutation isolation and one consistent committed view across concurrent promotion.
- **AC-694** Pin a queue head, place incompatible work ahead of eligible streams, race mixed and grouped claimers, settle a subset, expire and redeliver the remainder. Verify ordering, fairness, stream exclusion, precise attempts and generations, wakes, retention and independent service of other lanes.
- **AC-695** Restore a populated predecessor after interrupted copy, reject corrupt or unsupported data, compare all retained proofs and replay, detect coherently lost suffixes, missing receipts and bad projections, verify typed repair, reject direct stale timer, DAG and outbox handles before and after reclaim and clock rollback, fence late writers, and prove recovery on both sides of the first new effect.
- **AC-696** Publish reproducible paired runs per supported deployment with warmup, sample counts, fixed budgets, raw failures, wait graphs, work volume and integrity checks. Vary history, skew and backlog independently. Label synthetic and local evidence separately from provider and release certification.

### PostgreSQL optimization evidence

- **AC-697** Compare the active PostgreSQL provider with each optimization under matched durable settings and frozen limits. Reopen after same-key races, conflicting bindings, aborted writes, lost replies, stale-control attempts and interrupted claims. Compare actual plan work, CPU, WAL, trips, handle and output latency and final settlement for cold and reused plans, skewed and dispersed eligible and excluded work, different payload sizes and client placements. Prove equivalent authorized effects, ordering, recovery and progress under competing sessions. Retain all failed runs and withhold optimizations that fail the approved gain, correctness or regression criteria.

### SQL Server optimization evidence

- **AC-698** Compare the experimental SQL Server provider with each optimization under the same supported isolation, timeout and durability settings. Prove activation, identity, exclusion, lock failure, pooled session cleanup, clock, stale authority and commit reconciliation across blocked and cancelled operations and reopens. Compare driver trips, database work, log and lock waits, CPU, handle and output latency and final persisted settlement by placement, payload size and queue distribution. Include failed schedules and withhold candidates with unresolved timeouts, integrity errors or missed gain or regression criteria. Verify unchanged offline conversion and restore behavior.

- **AC-699** Verify the exact inherited method, pre-cancellation and unsupported modes. Cover resultful and resultless Durable starts, replay and reopened handles, every nonterminal and terminal status, original binding, failure and outcome, and terminal observation without output decoding. Force both creating and worker visits, delayed registration, inline rejection, later committed failure and cancellation acknowledgement before finalization. Verify unchanged output, Ephemeral settlement and DAG wait behavior.
- **AC-700** Exercise local and silent remote completion, cold restart, lost, duplicated, stale and concurrent hints, and the subscription and suspension races. Measure serialized reads and the one-second rescheduling bound with a controlled clock. Check missing projections, read faults, isolated cancellation, host stop, disposal, delayed provider cancellation and cleanup on every exit. Verify observation performs no workflow writes and never acquires execution authority. Include InMemory and real PostgreSQL and SQL Server against their supported configurations.

## Ordinary execution resources

- **AC-701** workflow-authoring. Eight builders, exact defaults, same normalized identity, repeated occurrences, unchanged unbound fingerprints, illegal composition and trimming
- **AC-702** developer-facing-surface. Immutable catalogs, sorted registration failures, no partial startup, policy fault and stale decision
- **AC-703** runtime-resource-governance. Physical peak, slow class, independent hosts, rolling burst at the boundary, lanes, non-barging and cancellation
- **AC-704** durable-persistence-and-outbox. Exact decision replay, lock order, no partial debit, recoverable wait and cleanup
- **AC-705** durable-runtime. Freeze at irreversible stop, no protected release, bounded discovery after lost signals, ninth unrelated job progresses
- **AC-706** quality-and-verification. Per-policy samples, independent #77 negative and verified-stop controls, provider measurements and release review

## Durable lease confirmation recovery

- **AC-707** On each provider, hold the owner after quarantine through both confirming calls. Require `Released`, then `AlreadyConfirmed` before owner release. Race two IDs, two tokens, normal release and a lost response. Prove exactly one group release and original winner, no duplicate admission, correct MG-064 precedence and eventual fenced publication. Reject unverified acceptance and malformed ticket substitution. [MG-086, DU-089]
- **AC-708** Interrupt before provider acceptance and verify that recovery retains quarantine and occupied capacity until trusted confirmation arrives. Recovery must never supply that confirmation. Exercise caller retry with the same ID and token. Interrupt after acceptance on both sides of the workflow checkpoint commit, change owner and advance the workflow version. Require eligible recovery without another confirmation, preserved terminal outcome, matching retained evidence, no premature purge and an unaffected successor. Exercise cancellation, timeout and repeated repair on all three stores within their durability boundaries. [DU-089, PR-092]

- **AC-711** Verify CR-082 using independent state and signal matrices covering distinct and overlapping guards, invalid values, repeated pure checks, current and stale authority, exact next actions, permitted bookkeeping and forbidden effects. Exercise common semantics in Ephemeral and Durable, including aggregate waits, deadlines, cancellation and immutable terminal outcomes. Verify lease evidence and outbox settlement on InMemory, PostgreSQL and SQL Server under takeover, expiry, replay and recovery. Include negative controls for each decision owner and prove no extra store operation or business dispatch.
- **AC-712** Certify PR-093 for all three providers with independent expectations over ordinary, continuation, DAG, typed and untyped event claims. Exercise every declared target and undefined values, legal follow-up and duplicate settlement, failure-limit poison, entry, release, materialization, cancellation, stale and superseded workers and lost responses. Test direct generation-zero settlement without a grant, supplied incarnation mismatch, redrive with correct, absent and mismatched grants, and obsolete generations. For both databases prove a lock wait across real database expiry and inject rollback only after retirement commits. Prove no additional effects or lost wake. Verify retained invalid data, read-only identification and unaffected work after reopen within each provider's durability boundary. Exercise archive, purge after inspection, unsubscribe, interrupted cleanup, bounded pruning and resumed eligibility with retained unknowns and healthy peers. Detect an injected missing target check on each write path. [PR-012, PR-019, PR-087, PR-093, DU-031, DU-032, DU-033, DU-051, DU-083]
- **AC-713** Verify CR-083 from a waiting instance in Ephemeral and Durable. Cover Ephemeral work that fails after a resource grant, a retry delay and an event, a durable failure published after confirmed lease release, and a lost lease. Cover faults that other rules keep alive: an uncommitted Ephemeral `Delay` continuation, a Durable resume fault that reaches quarantine, and a failed step that waits for its join. Compare the status, authored location and occurrence of root, branch and item step failures across both engines, and show that each engine's code and message are unchanged. Cover a deadline before, at and after the decision, a late failure after another final outcome whose deadline has also passed, accepted cancellation, termination, a failure elected before each control, and every terminal status. Verify code, message, authored location, occurrence and terminal time, a single terminal record, and parked workflows. Record the stored status at each decision so that a case from `Running` is not counted. Include a negative control for each check. Prove no extra store operation or step call.
