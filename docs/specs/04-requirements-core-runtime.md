# 4. Core Runtime & Authoring Requirements (CR)

Scope: authoring model, execution model, state model, lifecycle, and the serialized-execution
guarantee. These requirements apply to **both** engines unless marked otherwise.

## 4.1 Authoring

### CR-001 Code-first fluent builder
The library SHALL expose a fluent builder as the primary public authoring path for workflow
definitions. Separate ephemeral and durable staged builders expose only the capabilities valid
for the selected mode; saga has no v1 builder or placeholder surface.
Authors SHALL select ephemeral or durable mode before mode-specific methods are available,
and the shared compiler SHALL reject unsupported manually constructed graph nodes. The
normative capability and signature baseline is
[document 17](17-selected-mode-capability-matrix.md).

### CR-002 Immutable, validated definitions
`Build()` SHALL invoke the shared `DefinitionCompiler` and produce an immutable definition
backed by its compiled plan. `TryBuild()` SHALL invoke the same compiler and return
`Validation<TDefinition>` with every discoverable graph-wide diagnostic without publishing a
definition. Runtime execution SHALL NOT depend on mutable definition state. Compilation SHALL
verify structural integrity, selected-mode capability support, result/merge compatibility,
serializer availability, configured limits, and complete successful-path termination.
`Build()` SHALL throw one definition exception containing the same accumulated diagnostics.

### CR-003 Composite definition structure
Definitions SHALL form a tree: infrastructure steps and business steps share a common step
abstraction; container steps (`If`, root `While`, root `Parallel`, root `ForEach`, and lease
scopes) contain child steps. Of the conditional/loop/fanout operators, only `If` may nest in v1.
`While`, `Parallel`, and `ForEach` SHALL be absent from nested, branch, item, and leased builders
and rejected by the compiler on
hand-built nested graphs. The runtime executes the plan compiled from this tree. Every nesting/depth
limit is an explicit build-time error, never undefined runtime behavior.

### CR-004 Definition identity and versioning
Every definition SHALL carry validated immutable reference values `DefinitionId` and
`DefinitionVersion`; `DefinitionId.New()` SHALL never return `Guid.Empty`, `Parse` SHALL reject
its canonical text, `TryParse` SHALL return false/null for it, and the version SHALL reject
non-positive values. Registration of a definition
version SHALL be explicit; instances bind to the version at start (see DU-040).
The compiled format and deterministic **structural** plan fingerprint are immutable for that
identity/version. It covers node/member kinds and order, strong authored values, referenced
step/workflow types, static request values, and codec format. Registering another structure
under the same identity/version SHALL return a typed fingerprint conflict. Selector, projector,
merge/output bodies, step configuration, DAG mapping logic, and external-request construction
are opaque to v1 fingerprinting; changing any of them SHALL use a new `DefinitionVersion`.

### CR-005 `Init` owns input-to-state construction
The staged init builder SHALL expose only `Init<TInput>`, which is the single owner of converting
typed start input into private initial business state. `Init` transitions to the typed workflow
body builder. No parallel initialization path on the definition root SHALL exist.

### CR-006 Policies are decorators, not steps
`WithRetry(int maxAttempts, TimeSpan? fixedDelay = null)`, `WithStepTimeout(TimeSpan)`, and
ephemeral-only transient-pool guarding SHALL be declarative decorators applied to the immediately
preceding business step. Their relative order does not change semantics; each may appear at most once
for that step, and duplicate/misplaced decorators fail at the fluent call. `maxAttempts` is
positive and includes the initial policy attempt; `fixedDelay` is optional, fixed between attempts,
and non-negative. V1 has no retry predicate, backoff family, terminal-condition callback,
definition-wide retry, or failed-instance retry. `CompleteWithin` and persisted
`AcquireResources` are structural nodes rather than step decorators.

`StepResult.Failed`, a normalized unhandled business-step exception, and
`StepAttemptTimeoutException` consume an attempt and retry when another attempt remains.
Cancellation/termination/workflow deadline, authoring or codec validation, lease loss, runtime
invariant failure, and expected-version commit conflict SHALL NOT consume an authored retry.

### CR-007 Serialized definition format is deferred
No YAML/JSON/DSL definition format SHALL be introduced until code-first semantics are stable.
If introduced later, DSL semantics SHALL be verified for parity with code-first behavior by
the same acceptance suite.

### CR-008 Typed `End` and fixed outcome metadata
Every ordinarily completing workflow SHALL have exactly one root `End`. `End()` builds a
resultless typed workflow; `End<TOutput>(selector)` projects the last committed root-state snapshot
to an immutable typed output. Their named overloads MAY carry one fixed authored
`WorkflowOutcomeName`; unnamed completion uses the parameterless or selector-only overload, never
an explicit null. The output and optional fixed outcome SHALL commit atomically with root
completion and be queryable separately from in-progress state. A perpetual durable workflow SHALL
instead select exactly one unconditional root `ContinueAsNew` generation terminal and SHALL have
no `End`; `ContinueAsNew` does not satisfy an ordinary-completion `End` requirement. There is no
dynamic outcome-name selector in v1; dynamic business classification belongs in `TOutput`.
Null/default/empty outcome values are rejected rather than treated as unnamed. Outcome metadata
does not add statuses or structural exits: status remains `Completed`, and failure, cancellation,
termination, deadline, or runtime-invariant paths do not execute `End`.

### CR-009 Shared compiler diagnostics
The mode-first workflow builders and the separate `OrcaCore.Dag` front-end SHALL share one
compiler/validation contract.
Compiler diagnostics SHALL have stable machine-readable codes and structured authored-node,
instruction, scope, and branch locations where applicable. Codes and locations are contract;
human-readable messages MAY improve. Diagnostics SHALL be deterministic and ordered by
authored graph location and then code. The reserved code families and approved public
signatures are defined in [document 17](17-selected-mode-capability-matrix.md).
Document 17's complete workflow/DAG build and runtime-defense catalog is exhaustive for Phase 0:
no undocumented or duplicate-meaning emitted code is permitted. `AuthoredLocation.Value` SHALL
use its invariant `workflow:$`/`dag:$` slash-token grammar, zero-based eight-digit ordinals, and
canonical primary/related ordering without localized/free-form text. Every public runtime
failure SHALL derive from `OrcaCoreException`, expose one nonblank stable `Code`, and follow the
authoritative exception/failure mapping; normalized arbitrary author/integration exceptions use
the documented generic code rather than CLR type/message identity.

### CR-009a Authoring sessions have one explicit lifecycle
One internal authoring session SHALL own workflow-wide configuration and every authored-graph
mutation. Its state SHALL be exactly `Open`, `JoinPending`, or `Frozen`. Every builder façade and
join façade SHALL be valid only for the session, authoring epoch, and lexical-scope token that
created it; callback-local nested, branch, item, leased, and scope handles SHALL expire when their
callback returns.

Starting a root fan-out SHALL atomically move the session from `Open` to `JoinPending` and
supersede the originating root handle. Exactly one join selection SHALL commit that join, advance
the authoring epoch, move the session back to `Open`, and return a distinct successor root façade.
Selecting a root `End` or terminal `ContinueAsNew` SHALL atomically commit the generation terminal,
capture one immutable authored-graph snapshot, and move the session to `Frozen`. A completion
builder SHALL build or validate only that snapshot; repeated `Build()` and `TryBuild()` calls SHALL
therefore preserve structure, ordered diagnostics, and definition fingerprint.

A stale or superseded root handle, a duplicate join selection, any post-terminal mutation, an
escaped callback-local handle, or a losing concurrent authoring operation SHALL throw one
catalogued lifecycle `WorkflowDefinitionException` before mutating the graph. The closed diagnostic
mapping is `SFE-AUTH-LIFECYCLE-001` for a superseded epoch or pending join,
`SFE-AUTH-LIFECYCLE-002` for a duplicate join, `SFE-AUTH-LIFECYCLE-003` for a frozen session,
`SFE-AUTH-LIFECYCLE-004` for an expired lexical handle, and `SFE-AUTH-LIFECYCLE-005` for a losing
concurrent operation, as defined by [document 17](17-selected-mode-capability-matrix.md). At most
one authoring operation SHALL own the session mutation gate, so every rejected race leaves the
accepted graph unchanged.

Acceptance criterion: `AC-028`.

## 4.2 Execution model

### CR-010 Interpreter-owned orchestration
The runtime SHALL interpret the definition graph and own all orchestration transitions
(status, execution position, waits, branch state). Steps SHALL be passive: they execute and
return results; they never drive their own sequencing.

### CR-011 Step results carry control intent only
Step outcomes SHALL be expressed through an immutable result object (closed set, exhaustively
handled by the runtime): at minimum `Completed`, `Failed(error)`,
and `WaitForEvent(eventContract, correlationId)`. The dynamic wait result exists only for a
business step that must select its event or correlation after it runs; structural `Wait` is
  preferred. Results SHALL NOT carry business-state mutations. Every attempt receives a
  fixed-codec-detached copy of the last committed root/branch/item state. Mutable state may be
  changed through `StepContext<TState>.State`; immutable/value state is replaced with
  `ReplaceState`. Only the winning successful attempt may commit its copy. Failed, timed-out,
  fenced, and token-ignoring late attempts are discarded. Author-controlled `Yield` is absent.

### CR-012 Orchestration ownership rule
Steps MUST NOT call back into the runtime, spawn work that outlives the step, use exceptions
as orchestration signals, or otherwise make orchestration decisions outside the result
channel. This SHALL be enforced by API shape (the step context exposes no runtime surface)
and documented as the authoring contract. The runtime decision path SHALL be deterministic
given the same inputs — the prerequisite for durable replay. The execution context exposes
typed state and `ReplaceState`, resumed event, deterministic time, item/lease context where
applicable, and `StepExecutionContext` through its `Execution` property; it exposes no
orchestration or persistence service.

### CR-013 Async-first execution
All step execution and all potentially work-performing public operations SHALL be async and
SHALL accept a `CancellationToken`.

### CR-013a Ephemeral-only lambda steps
Ephemeral builders MAY author synchronous or asynchronous lambda step bodies for concise local
workflows. Durable builders SHALL require named step types created through host dependency
injection; captured delegates have no stable durable code/version identity and are absent from
the durable surface.

### CR-014 Failure semantics
A root-sequence step that returns `Failed` or throws after policy exhaustion SHALL move the
instance to `Failed`; later root steps do not execute. Inside a root `Parallel` branch or root
`ForEach` item, the
failure terminates that branch/item and is retained until the all-terminal join: `WhenAll`
fails the scope after every sibling finishes, while `WhenAllOutcomes` supplies it as typed data
to the merge. Neither join automatically cancels a sibling. Error details (type, message,
operation/attempt identity, timestamp) SHALL be captured in runtime state and be inspectable
through the management surface.

For ephemeral business-step failures, preserve the actual elected exception by
failure/attempt identity. Non-OrcaCore exceptions use existing WF-STEP-UNHANDLED;
OrcaCore errors retain their own code. Nonblank messages are copied verbatim; blank
messages use exactly `The step failed without an exception message.` in detached
data. Capture nullable ExceptionType as GetType().FullName with Name fallback.
Only the exhausted final retry and a sole propagated branch/item failure expose
that exact original through the ordinary output-unavailable wrapper's InnerException.
Do not rethrow/reset, reconstruct or expose a normalization wrapper. Preserve a
user-thrown TargetInvocationException; unwrap only a known engine invocation
wrapper at its boundary. A true SFE-JOIN-FAILED has ordered detached typed causes,
no live aggregate; recovered or timeout/cancel/terminate losers cannot replace the
terminal winner. Capture excludes DI construction, Init, merge/selector, codec
and lifecycle boundaries. Retirement releases engine references; delivered
exceptions remain caller-owned. Snapshots and Core/provider records never carry
the live slot. Durable runtime failure production stays null-type and its stored
failure bytes remain identical to base 0a8e375. [MG-071, OB-082]

### CR-014a Workflow failures retain authored and runtime occurrence provenance
Every `WorkflowFailure` SHALL carry exactly one immutable `AuthoredLocation` for the compiled
authored-graph position that produced it and exactly one runtime-created `FailureOccurrence`.
The occurrence union SHALL be closed to `Root`, `Branch(AuthoredBranchId)`, and `Item(index)`;
its constructors SHALL remain runtime-only. Both values SHALL attach when the failure is created
and SHALL NOT be inferred, replaced, or collapsed when the failure is projected or detached.

Propagating one failure SHALL preserve its code, message, authored location, and occurrence.
Aggregating multiple failures SHALL create one owning failure at the join's authored location and
occurrence while preserving every cause, with fixed branches ordered by authored branch order and
dynamic items ordered by item index. Every cause SHALL retain its own provenance.

The fixed codec `orcacore-json-v1` SHALL round-trip the complete failure graph through the
versioned closed discriminator allowlist `root`/`branch`/`item`, including the required branch ID
or non-negative item index. Unknown discriminator kinds or versions, missing variant data, and
otherwise malformed occurrence payloads SHALL be rejected rather than coerced.

Acceptance criterion: `AC-029`.

The fixed failure codec keeps legacy five-property nodes for null types and uses
the exact seven-property version-2 form for captured types: version=2, code,
message, authoredLocation, occurrence, exceptionType, causes, in that order.
New readers accept both forms recursively; duplicate/unknown/missing fields,
wrong versions, blank/null/wrong-type exceptionType and malformed provenance
reject. Unchanged all-null-type graphs retain exact legacy bytes; a mixed graph
retains legacy node shapes while typed descendants use version 2. Occurrence stays
version 1 and codec ID stays orcacore-json-v1 under the approved subformat amendment.
Old binaries reject typed nodes; matched new package versions are required.
ExceptionType is diagnostic only; Code remains identity. No type resolution,
exception serialization or serializer hook is permitted.

### CR-015 Execution position as structured fibers and scopes
The runtime SHALL track execution through a compiled plan containing stable instruction,
scope-plan, branch, and merge identities. Each active fiber SHALL carry one linear
instruction position and fiber-local progress; recursive execution-scope records SHALL carry
parent preservation, child membership, join/merge state, scheduler position, loop and scope
entry progress, and owned obligations. A frame-stack or cursor path SHALL NOT be the
canonical position or ownership model. The complete fiber/scope state SHALL represent nested
structures and rehydration exactly.

### CR-016 Synchronous completion bridge
Resultful `WorkflowInstanceHandle<TOutput>` SHALL expose typed
`WaitForOutputAsync(CancellationToken)`, and the typed `WorkflowStartResult` helper of the same
name SHALL project through `GetHandleOrThrow()` so callers need neither casts nor union switches
on the success path. `DagRunHandle` SHALL expose notification-driven
`WaitForTerminalAsync(CancellationToken)`. Workflow output registers before its first authoritative output read. DAG
terminal waiting may resolve its initial read directly; when pending, it joins a shared observation at the observed
version or registers and rechecks. MG-005 defines the typed outcome when admission or renewal is denied. The result is detached committed state. After a pending result, durable workflow output rechecks under MG-003
even without a local hint. Ephemeral output and DAG terminal waits use notifications without polling. Caller cancellation cancels only that local wait and SHALL NOT
request workflow, DAG-run, or child cancellation. A terminal workflow without output throws
typed `WorkflowOutputUnavailableException` carrying status and optional `WorkflowFailure`.

For retained ephemeral instances, MG-055–058 govern admission of that wait. An accepted start
is not an implicit subscription or retention lease. Count pressure can retire a completed
instance before a later direct/helper wait is admitted; then existing not-found applies even
though the job ran. Already admitted waiters capture a detached terminal result before releasing
their pin. Start-token cancellation before acceptance follows the provisional abort fence in
MG-055; local output-wait cancellation remains separate from workflow cancellation.

The approved issue #16 base-handle WaitForSettlementAsync(CancellationToken)
separately observes terminal final physical quiescence, for resultless and inherited
resultful ephemeral handles. It never changes output waiting into a physical join.
Its token is observer-local, and it creates no payload pin or host obligation.
Retired issued handles keep their completed receipt. Closed/Stopping permit passive
observation; after Completed/correct owner disposal the cached receipt needs no
DI, codec or user work. Pre-cancelled tokens cancel locally before mode/proof checks;
durable noncancelled calls throw NotSupportedException with no I/O. No settlement
helper is added to start results. Unaccepted starts have no handle/proof. [MG-070]

### CR-017 Runtime-owned execution quantum
Fiber turns, checkpoint cadence, and fair rescheduling are runtime decisions. Reaching the
configured instruction/time admission budget SHALL commit any already-completed transitions,
leave a continuation when work remains runnable, release the instance lane, and later resume
from the persisted position. No `Yield` result, builder member, alias, or placeholder is
author-visible in v1. Long-running application work must be split into bounded idempotent steps
or executed externally; an in-flight business step is not forcibly preempted.

### CR-018 Workflow and step time bounds
`CompleteWithin` SHALL set one absolute workflow deadline measured from instance start and
include admission, retries/fixed delays, delays, event waits, lease queueing, every
`ContinueAsNew` generation, and cleanup/quarantine decisions. Durable mode persists the same
absolute deadline across restart and rollover. When it wins, the runtime commits terminal
`TimedOut` with `WorkflowDeadlineExceededException`, stops new admission, cancels runtime-owned
wait/timer obligations, signals attempt tokens, suppresses branch/item merges, and performs
definite cleanup or quarantine without waiting forever for token-ignoring bodies.

`WithStepTimeout` SHALL establish one absolute deadline before dispatch for a retry-policy attempt
coordinate, including any uncertain host-loss redispatch under that coordinate. Durable mode SHALL
persist that deadline; ephemeral mode SHALL retain it only for the in-memory run. Subject to CR-030, reaching the
deadline before a winning result wins the timeout race, fences and discards that attempt copy,
and reports `StepAttemptTimeoutException`; a remaining retry
keeps `StepOperationId`, commits the next `AttemptNumber`, and receives a new deadline only at dispatch admission. A timed-out
body may
continue physically if it ignores its token, retaining its physical step-throttle/transient slot
until return, but it has no commit authority. Local scheduling uses runtime timers and `TimeProvider`. Durable elections use provider time
under exclusion. Polly does not decide timeout. Timeout never proves external work stopped.

Inside a durable lease scope, a timeout/ambiguous submit/recovered in-flight attempt moves the
live lexical obligation to capacity-reserving `AmbiguousHeld` while retaining the same
`StepOperationId`, `LeaseProtectionToken`, exact tickets, and units. A later retry SHALL NOT start
in the same process until a token-ignoring prior body returns; host-loss recovery MAY redispatch
the same attempt coordinate and identities only with trusted proof of return, process death
or a resource fence excluding stale protected action under the retained token. Retry success alone SHALL NOT erase
ambiguity. Ambiguous exit, exhaustion, cancellation, workflow deadline, forced termination, or
abandonment transfers to `Quarantined` before progression, and only trusted stop/fence proof may
release it.

### CR-019 Stable step-operation identity
Every business-step context SHALL expose `InstanceId`, runtime-created
`StepOperationId`, and positive `AttemptNumber`. One operation ID identifies one logical step
visit and remains stable across retries, timeout reconciliation, replay, process replacement,
expected-version conflicts, and competing durable drivers. A loop re-entry, another branch,
another `ForEach` item, or a new continue-as-new generation receives a new ID. `AttemptNumber` is
a retry-policy attempt coordinate, starts at one, and counts against `maxAttempts`; it is not a
count of physical CLR dispatches. Durable mode SHALL commit the operation ID, attempt coordinate,
optional absolute attempt deadline, and in-flight dispatch marker before dispatch. Uncertain
host-loss replay reuses that same coordinate and deadline and MAY physically redispatch without consuming another attempt;
only a committed retry transition increments the coordinate. If the persisted attempt deadline
has expired during recovery and no higher priority decision applies under CR-030, the runtime records that same attempt as timed out before dispatch
and either commits the next retry coordinate or exhausts the existing budget. This remains true
when `maxAttempts == 1`: uncertain redispatch reuses attempt one and never creates attempt two.
Ephemeral mode uses the same public shape without claiming crash survival. `AttemptNumber` remains
public diagnostics
and SHALL NOT be used as an external idempotency key;
provider/companion certification SHALL verify external create-or-observe identity uses
`StepOperationId` and SHALL record this arbitrary-adapter behavior as a trust boundary rather
than claim core can inspect it.

## 4.3 State model

### CR-020 Runtime state / business state separation
Every instance SHALL carry engine-owned runtime state and workflow-owned typed business state
as distinct categories (see glossary). Runtime metadata SHALL be queryable without
deserializing business state. Business state SHALL be serializable/deserializable across
persistence boundaries when persistence exists.

### CR-021 No live-instance leakage
Public APIs SHALL NOT expose mutable internal instance objects. `Start` returns a
metadata-only immutable snapshot; business state is readable only via a typed accessor that
returns a copy and fails with clear diagnostics on type mismatch.

### CR-022 Instance identity
Instances SHALL carry: `InstanceId` (globally unique, stable), `DefinitionId`,
`DefinitionVersion`, and a monotonic version/epoch for optimistic concurrency. Optional:
`StartIdempotencyKey`, `ParentInstanceId`, `RootInstanceId`. `StartIdempotencyKey` is a
caller-selected start-deduplication identity and SHALL NOT be accepted where an `InstanceId`
is required. `InstanceId`, `WaitId`, and `DagRunId` parsers SHALL reject canonical `Guid.Empty`
text through throw/false-null semantics. `InstanceId` identifies the logical execution, never
the current activation.

## 4.4 Lifecycle

### CR-030 Explicit transition table
Instance (and branch) lifecycle SHALL be defined by an explicit transition table with named
triggers. Illegal triggers SHALL be rejected with clear errors — not silently ignored.
The public `WorkflowInstanceStatus` set in both modes SHALL be `Pending`, `Running`, `Waiting`,
`CancellationRequested`, `Completed`, `Failed`, `TimedOut`, `Cancelled`, and `Terminated`.
`Completed`, `Failed`, `TimedOut`, `Cancelled`, and `Terminated` are immutable terminal states;
v1 never reopens them. `Paused` and `Parked` are not first-release public statuses.

At the serialized decision point both modes SHALL honor a prior final election through
cleanup, then a due workflow deadline, termination, an accepted graceful request, a due
step deadline and an eligible result, in that order. Equality is due. Cancellation suppresses
an unelected step timeout even if overdue, and suppresses an already scheduled retry.
A prior elected final failure stands. From `CancellationRequested` the permitted final
transitions are `Cancelled`, `Terminated` and `TimedOut` (workflow deadline only).
Retain the absolute workflow wake until final election. Persist any pending final decision
with its exact cleanup intent before publishing one terminal status, fact and notice.

### CR-031 Terminal behavior is precise
The behaviors of the terminal paths are:

- **Cancellation request (graceful, both modes).** `RequestCancellationAsync` commits
  `CancellationRequested` when work remains, signals in-flight steps via `CancellationToken`,
  cancels ordinary waits and timers, and subject to CR-030 and MG-010 commits `Cancelled` once definite cleanup
  or required `AmbiguousHeld -> Quarantined` lease transfer is recorded before progression.
  Repeated requests are idempotent.
- **Terminate (forced, both modes).** Immediate operator stop: no cooperative wait for
  in-flight work beyond the current commit boundary; runtime-owned waits and timers are
  forcibly resolved; no policies or compensation run; the instance commits `Terminated`.
  Durable resource ownership for protected external work is fenced from workflow resume and
  transferred to capacity-reserving terminal cleanup/quarantine until confirmed stop or an
  end-to-end protected-resource fence proves release safe (MG-064). `Terminated` alone is not
  proof that external work stopped.
- **Complete / Fail.** Per CR-014 and CR-032; the terminal state and its lifecycle event are
  consistent (MG-021 — no state without its event, no event without the state).
- **Workflow deadline.** Per CR-018, the deadline winner commits `TimedOut` with
  `WorkflowDeadlineExceededException`; it is distinct from cooperative cancellation and forced
  termination, commits any required `AmbiguousHeld -> Quarantined` transfer before terminal
  progression, and never reopens.
- **Host stop.** In durable mode, committed transitions persist at safe boundaries
  (DU-021) and restart resumes committed state. Ephemeral memory has no restart
  guarantee: Closed permits initialized starts/accepted work to drain; only Stopping
  cancels and joins physical work before Completed permits dependency disposal
  (MG-066–069). Incomplete retains ownership and never proves external effects stopped.

For each path, which lifecycle events fire and in what order SHALL be documented and tested.

Host-triggered cancellation starts only at Stopping; ApplicationStopping/Closed
does not issue a per-instance cancellation or termination. Initialization admitted
before Closed may finish and return Accepted while draining. Stopping's acceptance/
abort gate preserves authoritative original start errors/cancellation, immutable
terminals and physical ownership. Single-instance request semantics above remain
unchanged. [MG-066/067, AC-546]

### CR-032 Completion with unresolved runtime-owned work
An instance SHALL NOT reach `Completed` while runtime-owned waits or timers are unresolved,
unless an explicit policy cancels or ignores them. The chosen policy outcome SHALL be
observable.

## 4.5 Serialized execution guarantee

### CR-040 One logical mutator per instance
For a given `InstanceId`, committed state transitions SHALL appear in a single serial order.
Concurrent commands/events/branch completions racing on one instance SHALL resolve into an
outcome equivalent to some valid sequential ordering. This guarantee holds in both modes and
across all features. Only the current owner selects fibers, authorizes dispatch and accepts outcomes.
There may be no owner while idle. Owner identity is independent of thread affinity.

### CR-041 Enforcement layering
Ephemeral execution SHALL use one process-local reader per active instance with atomic
enqueue and retirement. Keep state and physical settlement pins alive across idle handoff.
Durable execution SHALL additionally require provider-fenced ownership and expected
version on advancement (DU-022). Neither reader may await user code or user cancellation
callbacks while holding the decision turn. Control and return work SHALL remain serviceable
when ordinary queues or dispatch slots are full. Yield after a bounded quantum.

### CR-042 Non-reentrancy by default
While an instance is executing, new commands/events for the same instance SHALL be queued,
retried, or rejected per explicit policy — never interleaved. Reentrancy, if ever offered,
is a separate advanced feature. Control, deadline and return turns SHALL remain serviceable while
a detached invocation is active. No other unfenced business invocation may enter that instance.

### CR-043 Atomic transitions
Each accepted mutation SHALL commit atomically. Every attempt operates on a codec-detached copy;
failed, timed-out, fenced, or late attempts MUST NOT partially advance observable state. Only
one successful attempt owns the winning state/position commit. A version conflict SHALL reload and revalidate the prepared decision without repeating author
code solely due to the conflict. A stale owner must leave the driver. After a crash, recovery restores the
last committed state plus the persisted operation/attempt coordinate and optional attempt
deadline; an uncertain dispatch is replayed under CR-019 without inventing another retry attempt.

### CR-044 Parallelism composes with serialization
Root `Parallel`, `WhenAll`/`WhenAllOutcomes`, and bounded root `ForEach` branches/items SHALL
execute as
deterministically scheduled cooperative fibers: at most one **unfenced** attempt owns commit
authority for an instance. A timed-out token-ignoring body may still execute physically against
its discarded copy while a retry or sibling progresses, but it cannot commit. Branches SHALL use isolated input/private state and communicate
through typed results and explicit merge, while all fiber, scope, merge, and ownership
transitions commit through the per-instance serialized path. True concurrent work SHALL use
separate workflow instances, DAG child instances, or external systems governed by explicit
cross-instance resource limits (see CP and MG requirements).

### Durable DAG implementation status

The [DAG coordinator](../../src/OrcaCore.Dag.Hosting/DagCoordinator.cs) discovers runnable work
and schedules mapping. The [child bridge](../../src/OrcaCore.Durable.Hosting/Dag/DurableDagChildBridge.cs)
connects admission to durable execution.
See [qualification scope](12-acceptance-criteria.md#durable-dag-implementation-status).

<details>
<summary>Historical approval record — implementation status at the time of review</summary>

<!-- dag-run-contract-proposal:start -->
#### Approved durable DAG run contract; source pending (2026-10-05)

CR-040/043: existing workflow serialization stays unchanged. The distinct DAG aggregate serializes through a current provider fence and expected version; child/run commits are separate, not cross-stream atomic.

Full exact independently approved contract: [Task 1.1 RC-3](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-3-remediation-2026-10-05.md), with its exact API catalog. Earlier contract links below are rejected history. Approved RC-3 checkpoint e6802a3 / evidence 578593e; source pending. The four-block canonical transition is independently approved and checkpointed at 1770b2b, evidence 18bf865, activation 89e3b18. Source/provider slices remain independently reviewed and incomplete.

Rejected RC-1 predecessor (resolved lease parts retained by RC-3): Dag.Hosting owns admission/mapping coordination; Durable.Hosting owns bridge-only lease access and role-free committed child-join/cancel coordination. Provider FIFO grants one bounded mutation turn (5s lease, 15s absolute cap), then release before idle/child/capacity waits. New arrivals cannot starve prior joins/cancellation. Expired boot-host observer hints have bounded cleanup; compact changed-node events retain one current full checkpoint, not a full snapshot per event. The earlier linked contract is the rejected predecessor; the superseded rejected contract/API catalog was [RC-1 remediation](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-1-remediation-2026-10-04.md). No source, canonical sync or new friend is claimed.

Rejected RC-2 refinement (2026-10-05; superseded by RC-3 below): read/decode/evaluate/normalize immutable inputs outside all lease turns; retain one physical evaluation per node/host and completed receipts across unrelated version conflicts/capacity deferral. Short commit turns only recheck and append. No mapper time budget or expiry failure exists. Exact operational pressure/gauges, provider production/test clocks, same-host FIFO outcomes, explicit captured host-limit parameter, reachable DAG-role cancellation and StartAuthorized-only persisted state were in the rejected RC-2 successor. DG-P19–21 require real-storage evidence before source approval.
RC-3 approved contract (2026-10-05; source pending): MaxConcurrentNodes remains ONLY the PER-RUN child/start-intent ceiling, never a host-global mapper pool. The distinct internal DagEvaluationParallelismPerRun=1 uses dedicated isolated run lanes and fair round-robin dispatch; a stuck mapper retains its own lane, not another run's permit. Evaluate only the lowest Ready ordinal in the free child window, zero look-ahead, one evaluation OR receipt/run/host; successful admission rechecks authored order under the fence, never mapper-completion order. Cross-host evaluation duplicates are allowed one/run/boot host. A newly Ready lower node invalidates a higher speculative receipt to avoid single-host order deadlock; capacity/time/unrelated versions do not. Non-success joins transitively block descendants. Ready hints ack bounded local wake acceptance before mapping and continuous wrapping discovery recovers acked/lost/poisoned hints. DG-P22–24 require real-storage ordering, isolation and wake/death evidence later, not current acceptance credit. Docs 08 CP-025/027, doc 12 AC-609/611/617 and doc 17's distinct-limit taxonomy keep their existing obligations. No mapper exactly-once promise, new option or friend is introduced. The four reviewed blocks are canonical at 1770b2b; this first uncommitted source slice implements typed stream identity only, not run persistence, mapping, pumps or the durable bridge.

Transition addendum: [1.3/1.4 P3 dispositions](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-3-1-4-rc-3-transition-addendum-2026-10-05.md). Mapping may be evaluated once per run/boot host on competing hosts and after the named precommit invalidation; no exactly-once mapper invocation is promised.

<!-- dag-run-contract-proposal:end -->

</details>

## Statically reachable ephemeral native path (issue #13; source-qualified, release pending)

The selected native path SHALL retain closed typed operations from authoring
through definition installation, identity/start snapshots, named/delegate steps,
queries/output, selectors/merges, typed waits/events, retry/timer/resource
callbacks, branch/item snapshots and failure construction. Supported execution
SHALL NOT rely on runtime-only generic instantiation, DynamicInvoke, compiled
expression IL, property-name dispatch, hidden-constructor discovery or dynamic
assembly loading. Bounded reflection requires individual metadata/analyzer proof.

Call the existing ephemeral role registration before metadata registration and
authoring on the native path. It installs the Core boundary by a static reference
without DI resolution, provider construction, step construction or work admission.
The JIT definition-first recipe remains supported. All physical work ownership,
Closed draining, acceptance/abort, commit authority, retention/pins/key expiry
and Stopping/Completed semantics remain unchanged. User-approved corrected checkpoint d8c55f3 / review-only child 25fa36c qualify this bounded source
recipe. Released preview.2 and capabilities outside that recipe receive no new
native support credit.
[NF-034, AC-563, AC-571–574]

## Runtime correctness clarification

### CR-004a Unambiguous structural fields
Compiler format 2 SHALL distinguish null (`null:`) from every non-null field. A non-null field SHALL encode its invariant-decimal UTF-16 code-unit length, `:`, and four uppercase hexadecimal digits for every code unit. This preserves punctuation, empty strings, supplementary pairs and accepted unpaired surrogates without UTF-8 replacement aliases. Numeric formatting SHALL be invariant; schema identities SHALL be sorted ordinally while authored ordering remains intact. Absent, literal named and opaque-selector outcomes SHALL remain distinct. Compiler format and the other existing binding/acceptance exclusions remain outside fingerprint inputs; fixed codec format remains included. Opaque code changes still require a new authored version. This completes unreleased format 2 and promises no legacy alias.

### CR-005b Workflow input and state fidelity

Before accepting an input or committing replacement state, the engine SHALL require that its declared fixed-codec representation survives reconstruction byte-for-byte. An unstable submission SHALL fail before start-key binding or instance creation. A lossy replacement produced by running code SHALL fail through its owning execution path before replacing committed state. [AC-328]

### CR-080 Immutable role and schema binding in both modes

Both compilers SHALL derive the same versioned, readable contract representation for equivalent roles. Record input, root state, output or explicit absence, branch/item/value roles and each path-specific wait, publication and subscription. Pin deployment nominal proofs per role (including family and concrete member types) separately from portable wire shapes. State revision is its schema digest pinned by the definition. The structural plan fingerprint retains its exclusions. Opaque semantics require a new authored version. Equal serialized bytes alone never establish type compatibility.

Manifest format 1 SHALL use canonical UTF-8 JSON with deterministic field order, explicit null/absence, ordinal-sorted sets and maps, invariant integers, escaped UTF-16 code units and preserved authored and encoded member order. Include codec ID, primitive kind and width, collection representation, encoded names, nesting, enum values, requiredness, null representation, product converter formats and approved discriminators. Compare canonical bytes as well as SHA-256 at registration. Generated and reflection metadata SHALL agree. Reject missing metadata, unapproved polymorphism, cycles and omitted data before mutation. A shape is not authorization to reinterpret an old nominal binding.

Each catalog SHALL bind a concrete event name and version to a single wire shape or explicit no-payload production. A signal-only wait claims no producer shape and grants no typed access. Static typed descriptors are trusted declarations. Dynamic waits SHALL bind the selected trusted descriptor and its nominal proof before consumption or parking. Event wire identity never depends on CLR names. Untrusted bytes cannot declare a contract. Incompatible wire changes require a new event version.

Validate mode, host compatibility, structural and manifest conflicts before publishing any handle. Compare all duplicates within a staged batch. Reuse the existing typed registration conflict and report the first differing role/path and expected/actual schema digests without values. Reference lookup SHALL validate hidden binding identity as well as typed handle and plan. Verify before typed start, read and resume. Ephemeral keeps one local catalog for the host lifetime. No cross-process recovery is implied.

## Protected Durable outcomes

### CR-081 Failure and physical invocation evidence

This amendment specializes CR-014a, CR-018, CR-019 and CR-030 for Durable protected execution. Keep authored failure code, location, cause, generation, fiber and occurrence through settlement. A structural decision has no fabricated step operation, attempt or dispatch. An unelected pure decision may be reevaluated under existing replay rules. Once elected it SHALL NOT be rerun to finish cleanup.

Distinguish opportunity for entry, actual return, external effect and publication. Only a committed position that excludes possible entry and fences the earlier writer proves non-entry. An absent row, local acknowledgement, process observation, expiry or version match alone proves none of these. A physical return covers only the original invocation. Preserve the original operation, ordinal and absolute deadline across permitted redispatch. Require a current grant and fresh dispatch identity for each permitted re-entry. For the same operation, narrow CR-018 on every host. If entry was possible, require exact return or trusted proof of process death before retry or redispatch. A resource-only fence can satisfy MG-064 for detached work but cannot by itself exclude a still-running body. Never overlap protected invocations of the same operation. A committed policy retry advances the ordinal exactly once. Its new attempt deadline starts at dispatch admission after eligibility and capacity. A new ordinal cannot bypass physical exclusion.

A pure structural failure creates no new effect. A completed synchronous step resolves that invocation alone. A successful submission can outlive the step. Retain outstanding work under DR-082 until verified terminal validation or quarantine on unresolved exit. A post-entry failure requires verified evidence under DR-082 to establish a definite rejection before effect or a fully cleaned-up effect. Otherwise record uncertainty, including on the original worker. Timeout, ambiguous submission and recovered possible entry remain ambiguous. A retry, later proof for another dispatch, duplicate suppression or later success never clears earlier ambiguity. Apply CR-030 under provider time at election and again before admission or publication. Commit the winning workflow final election with its intent before deferred cleanup. A winning unrecoverable root failure remains Failed even if a deadline becomes due during cleanup. Delay publication until required dispositions complete. An item or branch failure remains local and cannot preempt a later workflow deadline.

### CR-082 Internal lifecycle decisions

For workflow command eligibility, protected lease reconciliation and outbox attempt settlement, each owning component SHALL declare legal transitions with typed state, signal and required facts. The read-only query and application SHALL agree under identical facts. Only a permitted change may supply a target. Preserve distinct replay, rejection and revalidation behavior. The query SHALL perform no mutation, I/O, clock sampling or effect. It SHALL confer no authority. Application SHALL revalidate current evidence and authority at the existing serialization or transaction boundary. Preserve CR-030 through CR-032 and CR-040 through CR-044, aggregate fiber status, terminal immutability and separately authorized cleanup.

### CR-083 Failure while waiting

The transition table SHALL permit `Waiting` with `Fail` to reach `Failed` for a failure that ends the instance. Existing join, retry, quarantine and lease rules SHALL decide which failures do, and SHALL apply before this transition. The failure SHALL first win the CR-030 election. A workflow deadline that is due, a termination or an accepted cancellation elected before the failure SHALL win, including when an engine still stores `Waiting`. A failure elected earlier SHALL stand. `CancellationRequested` and the terminal statuses SHALL have no `Fail` transition. An elected failure SHALL NOT be discarded while the instance remains nonterminal. Preserve failure details under CR-014 and CR-014a, lease release evidence and parking. When the same step failure, after policy exhaustion, ends equivalent workflows in both modes, the final status, authored location and occurrence SHALL match. This transition SHALL NOT change the code, message or other details that either mode already reports.

## Ordinary execution resources

Admit all applicable ordinary limits together. Require positive ceilings and windows. The total rate counts all starts in (now − window, now]. Per-lane rates require fixed concurrency and replace the total rate. Each retry spends a new start. Return frees concurrency only, even on failure. Local grants survive logical timeout until physical return.
