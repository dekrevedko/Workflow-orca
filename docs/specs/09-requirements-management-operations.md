# 9. Management & Operations Requirements (MG)

Scope: the management/operator surface, lifecycle events, operational statistics, stuck
detection, resource lifecycle (activation, eviction), and resource governance. Management
commands are runtime/operator concerns — never workflow graph steps.

## 9.1 First-release instance management

### MG-001 Typed handles, not bulk fluent management
V1 SHALL expose the typed definition and instance handles in document 17 rather than a broad
engine-wide `All().Where(...).Command()` surface. Registration/start is definition-scoped;
inspection and lifecycle commands are instance-scoped. Handles carry validated identities and
grant no access to live runtime objects. Bulk fluent selection remains future design-visible
work and has no first-release interface, extension method, or placeholder.
Runtime-owned keyed correlation lookup and trusted lease-obligation diagnostics are separate
internal/advanced capabilities; neither creates public instance enumeration, multi-ID retrieval,
filter/count, or bulk mutation.

### MG-002 Immutable instance and wait snapshots
`WorkflowInstanceHandle.GetSnapshotAsync` SHALL return `WorkflowInstanceSnapshot` with instance,
mode, definition identity/version/structural fingerprint, exact `WorkflowInstanceStatus`,
timestamps, optional fixed outcome/failure, and all `ActiveWaitSnapshot` values. Wait snapshots
carry `WaitId`, `AuthoredLocation`, the matching facts of MG-080, registration time, and optional
deadline. A terminal workflow timeout is represented by the instance `Status` and `Failure`; an
active structural wait deadline is represented only by its `ActiveWaitSnapshot`. The v1
application snapshot intentionally omits the absolute workflow deadline and active step-attempt
ordinal/deadline/outcome. Those in-flight facts remain runtime state surfaced through
logs/traces and advanced operational diagnostics, while any capacity-reserving quarantine is
reported separately by `IDurableResourceLeaseDiagnostics`. Snapshot construction grants no
authority and values are fixed-codec detached.

### MG-003 Committed state and typed output only
`GetStateAsync<TState>` SHALL return a detached copy of the last committed **root** state and
throw `WorkflowStateTypeMismatchException` on a mismatched requested type. It SHALL never expose
private branch/item state or an in-flight attempt copy. Only resultful handles expose
`GetOutputAsync<TOutput>`, returning closed `Pending`, `Available`, or `Unavailable` variants;
resultless handles have no output member. Resultful handles additionally expose
`WaitForOutputAsync(CancellationToken)` returning `TOutput`, and typed start results expose the
same success helper after `GetHandleOrThrow()`. Waiting SHALL subscribe before the first authoritative
read, throw `WorkflowOutputUnavailableException` for terminal-without-output, and treat caller
cancellation as local. After each completed Pending read the durable wait SHALL schedule its next
authoritative read within one second, subject to scheduler and provider availability. Local hints
may wake it sooner. Each waiter SHALL serialize reads and coalesce accumulated signals without
catch-up bursts. Caller cancellation, host stopping or owner disposal SHALL cancel the wait and signal an
outstanding read. No further reads are scheduled. The waiter releases its timer and subscription
when its outstanding query returns, including on query failure. A slow provider can delay cleanup. A missing projection throws `WorkflowInstanceNotFoundException`. Other query
failures propagate to the caller for retry. Ephemeral waits remain notification-driven without polling. Ephemeral calls require retained-instance
admission under MG-057: an admitted wait pins its instance, but a successful start alone does
not reserve a future wait or guarantee a minimum observation window.

When a correctly typed durable state read observes an absent checkpoint, the facade SHALL read
the instance projection. An existing projection yields `WorkflowStateUnavailableException` with
code `WF-STATE-UNAVAILABLE` and the instance identity. An absent projection yields
`WorkflowInstanceNotFoundException`. A checkpoint committed after the absent read is available
to a subsequent query. A present checkpoint follows the existing validation and detached decode.
Use `GetSnapshotAsync` for lifecycle status.

The sole live-reference exception is an elected ephemeral business-step original
in WorkflowOutputUnavailableException.InnerException. Failure remains detached and
authoritative, including nullable diagnostic ExceptionType; snapshots, state/output
values and branch/item data never hold the original. See MG-071.

### MG-004 Bulk/destructive management is deferred
Any future broad selection, retry, archive, purge, or destructive breadth contract must define
authorization, previews/confirmation, per-instance outcomes, and provider/reference safety.
V1 does not predeclare `All`, `Where`, bulk `Terminate`, or bulk `Purge` members.

### MG-005 Snapshots and closed outcomes only
Queries return immutable detached snapshots/copies; commands return closed outcome values,
never live query values or mutable runtime authority. MG-071 permits only the
separate ephemeral exception carrier, which is not a query value or disposal proof.
`DagRunHandle.WaitForTerminalAsync` SHALL return
one committed terminal `DagRunSnapshot`, or throw `DagRunFaultedException` when its authoritative
recheck observes a nonterminal integrity fault. Pending callers share a subscription per host boot, run and observed
version. If admission or renewal is denied at the 64-subscription limit, one authoritative read for that
observation gives terminal and integrity-fault outcomes precedence. Otherwise each pending public caller
receives retryable `DagObserverCapacityException` with the run ID and limit. Public waits do not poll.
Cancellation ends only that caller's wait. The last departure cleans up its own subscription. A fault reconciled before recheck is not reported. Fault
snapshots retain Running or CancellationRequested as derived from checkpoint nodes; cancellation
while faulted returns AlreadyRequested only for a committed request, otherwise throws without
committing. See doc 17 §17.2.6 for run-input binding and integrity classifications.

## 9.2 First-release commands and deferred operations

### MG-010 Exact v1 command and event set
Each `WorkflowInstanceHandle` SHALL expose `RequestCancellationAsync` and `TerminateAsync`.
Cancellation returns `Requested`, `AlreadyRequested`, or `AlreadyTerminal`; termination returns
`Terminated` or `AlreadyTerminal`. Durable `IWorkflowEventIngress` separately accepts the closed
direct/correlation/definition-fanout/start-or-deliver route union from EV-010/012. Definition
handles expose typed `StartOrGetAsync` in both modes, with durable mode providing restart-safe
binding. Ephemeral start bindings instead follow the retained-instance lifetime in MG-058;
an expired key can create a new execution even if the earlier execution produced effects.

MG-066–069 add an ephemeral host-lifetime precondition, not a workflow retry,
pause/resume/archive/purge command. Typed definition handles still own starts.
Closed refuses new/replayed starts but allows already-initialized pending starts
and accepted-instance work to finish; Stopping alone seals live operations.

### MG-011 Durable management commands are deferred
Public `Pause`, `Resume`, failed-instance/step management `Retry`, `GetHistory`, `Archive`, and
`Purge` are deferred in both modes. They SHALL be absent from assemblies and compile fixtures.
Durable provider retention, telemetry, and internal remediation do not imply those application
members.

### MG-012 Recovery boundaries are explicit
V1 recovery comprises wait/timer/event continuation, bounded step retry on the same logical
step operation, crash rehydration, resource reconciliation, cancellation request, and
termination. It never reopens `Completed`, `Failed`, `TimedOut`, `Cancelled`, or `Terminated`.
Failed-instance retry requires a future new-generation identity/state/output/lineage amendment.

### MG-013 Pause/resume reservation (deferred)
`Paused`, `Pause`, `Resume`, pause-window buffering policy, and resume-with-discard are not v1
status or API surface. Their former proposed semantics are historical only. A future amendment
must specify admission, in-flight attempts, wait matching, timer/event buffering, restart,
authorization, and interaction with leases before adding them.

### MG-014 Internal poison/remediation is not an application handle API
Hosts/providers SHALL surface malformed continuation or runtime-state faults operationally and
must never hot-loop or guess execution position. Any advanced compare-and-act repair remains in
runtime-protocol/operator tooling. V1 instance handles expose no `Rearm`, raw stream version,
diagnostic ticket, `Retry`, or `Resume` member.

## 9.3 Lifecycle events

### MG-020 Instance and step lifecycle events
The runtime SHALL record first-class lifecycle events. V1 instance events include created,
activated, evicted, started, suspended/woken, cancellation-requested, completed, failed,
timed-out, cancelled, terminated, and stuck-detected. Step events include scheduled, started,
completed, failed, retried, timed-out, cancellation-signalled, late-result-discarded, and
stuck-detected. Step events carry `StepOperationId` and `AttemptNumber` where applicable without
treating either as a routine metric label. Archive/delete events are reserved for the deferred
public retention capability, though providers may emit internal retention audit records.

Automatic ephemeral terminal retirement emits only best-effort internal `evicted` observation
after actual removal. It does not introduce an application archive/delete event. A provisional
abort fence is internal cleanup, not an application-issued termination command; OB-026 owns that
telemetry distinction even when the implementation shares the termination primitive.

### MG-021 Durability of lifecycle events
The contract SHALL state which lifecycle events are durable (published via outbox,
survive restart) vs best-effort in-process, per mode. Terminal-state events SHALL be
consistent with actual state (no completion without its event; no event without the state).

## 9.4 Observability and statistics

### MG-030 Operational statistics
Broad application enumeration/count/statistics SHALL remain absent from first-release handles.
Provider/operator services SHALL expose retained operational statistics through
`IWorkflowOperationalStore`: groups by definition/version/status, active waits by definition/event
name, stuck instances by definition, and provider-authoritative pressure for active instances,
waits, streams, checkpoints, continuation records, and external outbox records. The grouped and
pressure snapshots are safe for periodic host observation; the port does not promise age buckets or
raw instance enumeration. This advanced port is not a fluent application query surface. Retention, archive,
purge, and poison maintenance for durable records belong to `IWorkflowProviderMaintenanceStore` under operator policy;
they do not approve public lifecycle commands.

### MG-031 Pressure metrics
Durable statistics SHALL include history/stream growth, checkpoint lag, outbox backlog, and
active-instance pressure (DU-052).

### MG-032 Lifetime tracking
Every retained instance SHALL track: created, last transition, last active execution, current-status
entry time, total age, current wait age, terminal time. Every executing step SHALL track:
start time, optional progress heartbeat, expected timeout, completion time, outcome.
Application operations use runtime `TimeProvider` for local timestamps and scheduling.
Provider time under exclusion governs durable start, deadline, admission and election.
Caller-supplied timestamps are limited to protocol/custom-host seams and deterministic test
fixtures.

## 9.5 Stuck detection and timeouts

### MG-040 Stuck detection
The engine SHALL detect apparently-stuck steps (execution beyond timeout, no heartbeat beyond
threshold, executing-after-crash without reconciliation) and instances (non-terminal without
progress beyond threshold, waiting past expected expiry without outcome). Detection SHALL
produce observable signals (lifecycle events + queryable flags), never silent internal state.
Thresholds are validated host/operator policy; v1 exposes no author-level global options object.
Durable hosted inactivity observations SHALL follow MG-084.

### MG-041 Timeout enforcement
Per-attempt `WithStepTimeout` and whole-workflow `CompleteWithin` deadlines (EV-052) SHALL be
enforced deterministically and reflected in lifecycle events and statistics. A workflow
timeout with unresolved protected work SHALL expose quarantine/cleanup state rather than
pretending terminal status released its lease.

## 9.6 Resource lifecycle (activation & eviction)

### MG-050 Safe eviction
Idle durable in-memory activations SHALL be evictable without correctness loss: waiting instances with
no runnable work, idle instances between commands, and terminal instances after durable
terminal handling. Instances currently executing a step, mid-commit, or holding
non-delegated short-wait wake-ups SHALL NOT be evicted. The requirement is *safe eviction*
semantics; LRU or idle-timeout is an implementation strategy.
This is durable activation eviction, not permission to discard an active/waiting ephemeral
instance. Ephemeral retirement obeys MG-054–058 and has no rehydration promise.

### MG-051 Eviction policy dimensions
Durable residency policy can configure active idle timeout, optional wait-residency optimization,
max resident activation count, and memory-pressure eviction. These are memory-residency controls,
not an independent workflow-instance/advancement admission ceiling. Every committed durable `Wait` is a safe cold-eviction
boundary; authors do not select residency (EV-040).

### MG-052 Eviction preserves single-mutator
Eviction releases ownership cleanly; rehydration reacquires it; at most one logical mutator
exists at any time, under any eviction/reactivation race (CR-040).

### MG-053 Terminal instances leave memory quickly
After terminal state and lifecycle handling are durably complete, durable activations SHALL be evicted
from active memory while remaining durably queryable per retention (DU-050).
Accepted ephemeral instances instead follow host-lifetime retention unless the host opts into
MG-054; no shared terminal-memory wording overrides its physical-settlement and pin protections.

### MG-054 Explicit ephemeral terminal retention policy
`EphemeralEngineHostOptions.TerminalRetention` SHALL default to null. Accepted instances and
their start bindings then remain for the host lifetime and no retention timer exists. The
optional immutable `EphemeralTerminalRetentionPolicy.Create(int maxRetainedInstances,
TimeSpan maxAge, TimeSpan sweepInterval)` has get-only `MaxRetainedInstances`, `MaxAge` and
`SweepInterval`. It rejects count below one, nonpositive age/interval, interval greater than age,
or interval greater than one day, in parameter order with `ArgumentOutOfRangeException` naming
the parameter. Registration freezes owned values and fingerprints all values plus enabled state;
equal values compose idempotently and differing values conflict before service mutation.
All positive intervals within those ceilings, including one tick, are valid; very small intervals
can cause continuously busy sweeps/CPU overhead and SHALL be documented without silent clamping.

Closed does not unbind accepted records or alter this policy; accepted operations,
idle retirement and normal not-found races continue during drain. Stopping seals
and joins retention producers, and Completed freezes retained metadata until owner
disposal. New/replayed starts remain refused throughout Closed and later. [MG-066/067]

### MG-055 Physical settlement and provisional aborts
Accepted active, waiting, delayed or cancellation-requested work, and terminal work with
unsettled owned root/branch/item attempts, callbacks, continuations or commits, SHALL be
protected regardless of count/age. Ownership is registered before dispatch and cleared only on
definitive physical completion, whether or not throttles/pools exist. Terminality, a free path
token, elapsed time or a cancellation ACK is not settlement or proof external effects stopped.

Cancellation of a start observed after runtime creation but before facade acceptance, or an
exception escaping after `Init` before acceptance, SHALL abort the unaccepted provisional unit.
Before returning the original error, its owning lane fences it to `Terminated` with cleanup
authority independent of the caller token, preserving any already committed terminal status.
No facade binding, start-key binding or handle is published. It stays outside the accepted
retention budget and is released eagerly after physical settlement even with retention off.
If atomic acceptance wins, return `Accepted`; later start-token cancellation cannot cancel the
accepted workflow. An abort error is not evidence that no step/effect ran or that retry is safe.

Host closure is not an additional provisional-start error: initialization admitted
before Closed can finish and publish Accepted during drain. Only still-unaccepted
starts losing the Stopping election use the host-stopping abort path, preserving
authoritative original errors and physical settlement. Existing start-token and
post-Init exception abort rules above remain unchanged. [MG-066, AC-546]

### MG-056 One complete ephemeral retirement unit
Retirement SHALL remove the runtime instance, retained state/output/failure ownership, facade
instance/start bindings, obsolete routing/timer/notification/retention records and all per-instance
`EphemeralWorkflowEventRouter.accepted` deduplication entries together. Definitions remain
registered. No permanent retired-ID/key tombstone or deferred cleanup queue may grow with jobs.
Stamp monotonic settlement age once after physical settlement and facade publication, with a
unique increasing settlement ordinal. On publication/settlement, final operation-pin release and
each non-overlapping idle sweep, retire expired eligible units first and then oldest eligible units
until the host-wide count across definitions is at most `MaxRetainedInstances`, before the
triggering operation completes. Reads/replays do not refresh age/order. Age retirement is on the
first sweep at/after `MaxAge`, subject to scheduler delay; wall-clock jumps do not alter age.
Active/unsettled and transiently pinned units are additional to that eligible-terminal budget.
After work/operations settle, every owned per-instance collection plateaus at the configured
count. Count pressure can retire sooner than age: neither minimum retention time nor byte/RSS,
active/stuck-work, registered-definition or caller-owned-copy bounds are promised.

### MG-057 Retained handles and output waiting
Handles grant identity, not a lifetime lease. Pin admission and retirement SHALL linearize:
pin-first protects the unit until a coherent detached query/terminal wait result is captured;
retire-first rejects new operations. A pre-existing output wait keeps subscribe-then-recheck,
no polling/missed wakeup, exactly-once pin release on result/error/local cancellation, and no
workflow cancellation from local wait cancellation. Merely returning `Accepted` or a handle
does not subscribe or pin a later wait. Every ordinary runtime operation on a retired handle, and
`GetInstanceAsync` for its old ID, throws `WorkflowInstanceNotFoundException` with existing
`WF-INSTANCE-NOT-FOUND`; retained definition/type mismatch rules remain exact. Caller-owned
detached values and completed wait results remain valid; an old handle never addresses a new ID.
The sole passive exception is MG-070 settlement on an already-issued handle: its
completed receipt survives retirement without lookup, payload pin or resurrection.

Count pressure may retire a completed job between start return and direct/helper wait admission.
That wait throws not-found despite the job having run, and its now-unbound key can start a new ID
and repeat effects. Not-found after `Accepted` is not proof a run never started or permission for
an effect-safe retry. Size the retained count above completions possible during the caller's
start-to-observe gap and retain independent effect deduplication where required.

### MG-058 Start binding lifetime equals actual retirement
While a unit is retained/protected/pinned, compatible definition/version/fingerprint/fixed-codec
input replay returns the same ID with `WasExisting = true`; changed intent returns the existing
closed conflict without mutation. Actual atomic retirement removes the key and unit visibility
together; elapsed age alone does not unbind it. A later valid start on that unbound key creates a
fresh runtime-minted ID with `WasExisting = false`. Concurrent replay/start/retire must observe
one complete side of the visibility boundary, never a binding to missing data or two newly
accepted instances for one current key. Host-local start deduplication ends there; physical
side-effect exactly-once and durable retention are separate obligations.

## 9.7 Concurrency and durable resource governance

### MG-060 Concurrency limits
The engine SHALL support a host-owned per-instance structured-path ceiling and host-local
exact-step-type execution throttles, complementing (never replacing) per-instance serialized
commit authority: serialization is correctness; governance is capacity. V1 SHALL NOT expose an
independent host-wide workflow-instance/advancement ceiling or an untyped general-body ceiling.

The public taxonomy SHALL distinguish: (1) a per-step execution throttle held only around one
attempt, (2) an ephemeral named cross-instance transient pool that is host-local and
re-evaluated after restart, (3) the host-owned
`MaxConcurrentExecutionPathsPerInstance`, (4) DAG-host `MaxConcurrentNodes`, and (5) a
persisted durable resource lease owned by an exact lexical scope occurrence. These names and
lifetimes SHALL NOT be aliases. Mode availability is normative in
[document 17](17-selected-mode-capability-matrix.md).

`StructuredExecutionHostOptions` owns the positive path ceiling and copied
`StepExecutionThrottle` list. `EphemeralEngineHostOptions` combines it with copied
`TransientPoolDefinition` values; `DurableEngineHostOptions` combines it with
`DurableResourcePoolOptions`. Every `StepExecutionThrottle.For<TStep>` is keyed solely by exact
step type; v1 has no untyped global, per-definition, or step-category scope. Duplicate step
types/pool names and non-positive capacities fail startup. Options for one engine role never
silently configure the other. Saturation parks the exact requesting owner until grant or
governing cancellation after releasing the instance turn; it is not workflow failure. V1 has no
fail-fast/capacity-wait-timeout policy or custom transient-governance SPI. Driver segment
budgets such as `MaxSegmentDuration` remain a separate fairness mechanism, not a capacity-wait
exit.

The ephemeral host may additionally configure MG-054's terminal-retention policy. Its eligible
retained-data count has no role in path/step/pool/DAG admission and never releases physical
capacity or evicts active/waiting/unsettled work to satisfy a memory budget.

Authors SHALL NOT configure a definition-wide execution-path ceiling. The host owns
`MaxConcurrentExecutionPathsPerInstance`; fixed root `Parallel` branches are admitted in authored
order. Root `ForEach` may declare a positive node `MaxConcurrency`, whose effective limit is
the lower of the node value and host ceiling. `MaxConcurrentNodes` governs DAG child-instance
admission separately, counts every started nonterminal child including one parked in a workflow
wait, and cannot override resource pools.

The execution-path ceiling SHALL use one countable token model. A runnable root, branch, or item
owns one token; it releases that token when parked on a wait, delay, resource request, or join,
and reacquires one before progress. A parent releases its token before admitting branches/items
and reacquires one only for merge/continuation, so ceiling one cannot deadlock fanout because its
parent is waiting. Root-fanout branches/items share the same pool and queue by authored ordinal/item
index. `ForEachOptions.MaxConcurrency` separately counts admitted nonterminal item scopes,
including parked items. A fenced token-ignoring attempt owns no logical path token but keeps its
physical step-throttle/transient slot until it returns.

### MG-061 Named shared pools (ephemeral only)
The ephemeral engine SHALL support host-local pools shared across unrelated ephemeral
workflows. `WithTransientPool(TransientPoolName)` guards the immediately preceding ephemeral
business step and may appear at most once for that step; multiple pool definitions may coexist
on the host, but one step cannot stack them. No durable builder exposes it. Step code never acquires synchronization
primitives directly. `TransientPoolName` is not interchangeable with `ResourcePoolName`.
Transient pools bound in-process execution only, vanish on process exit, and make no restart or
cross-process claim. Durable workflows use per-step throttles and/or MG-062 durable pools.

When an ephemeral fiber cannot obtain transient capacity, it SHALL record an owned
blocked obligation, end its quantum, and release the instance mutation turn. It SHALL NOT
await capacity while retaining the instance turn.
Pending transient admission cancels with its owner, but a granted slot remains counted until
the actual guarded step body returns or stops. Forced workflow termination SHALL NOT free a
slot from a still-running body; process exit resets host-local capacity only after in-process
work has stopped.

### MG-062 Durable resource pools (tickets)
For work that consumes an external capacity-bounded resource for its whole lifetime — the
canonical case: an external job holding database connections while its owning instance is
cold-waiting — the engine SHALL support **durable named resource pools** with **ticket
(lease)** semantics:

- a pool is a durable, provider-partition-wide entity created by
  `DurableResourcePoolDefinition.Create(ResourcePoolName, capacity, reviewAfter)`; capacity and
  review interval are positive, and multiple distinct names may coexist;
- acquisition is a durable scoped structural `AcquireResources(request, body)` node on the
  durable root, a root `If`/`While` nested body, or an independent root-`Parallel` branch/
  root-`ForEach` item builder when no live ancestor lease is active — step code never takes
  locks and no ephemeral builder exposes it; a leased body may sequence and decorate steps,
  nest `If`, wait, and delay, but exposes no `Parallel`, `ForEach`, or `While` and cannot acquire
  another lease;
- one immutable `ResourceLeaseRequirement` is created only through
  `Require(ResourcePoolName, units)` and carries a positive integer unit count;
  `ResourceLeaseRequest.Create(first, additional)` copies its inputs, is non-empty by shape,
  and rejects null requirements or duplicate `ResourcePoolName` values;
- acquisition behaves like a wait: with no ticket available, only the requesting fiber parks
  (cold-capable), unrelated siblings remain runnable, and the instance is globally `Waiting`
  only when no runnable fiber remains; grants flow through the pool's serialized durable
  command lane, FIFO by committed request sequence with no v1 queue-policy plug-in;
- a persistent owned-lease record follows `Queued -> PendingCommit -> Held -> ReviewMarked ->
  AmbiguousHeld -> Quarantined -> Released`, with cancelled-before-grant and `LeaseLost` terminal
  side paths, and carries a runtime-generated
  `LeaseObligationId`, instance, continue-as-new generation, authored node, fiber
  occurrence, scope-entry occurrence, exact ticket set, and provider ownership generation;
  `AuthoredLocation` or a reusable holder string alone is not sufficient;
- pending-commit reservations and held tickets survive restarts and cold waits and reserve
  units across definitions, instances, and hosts sharing the store;
- the ticket remains held while the lexical body executes or is parked in `Wait`; release is
  symmetric and automatic before the parent builder resumes after normal body completion or a
  causally definite failure/cancellation path. Forced/ambiguous cleanup follows the
  fenced/quarantined rule in MG-064 rather than treating terminal status alone as proof that
  protected work ended.

`DurableEngineHostOptions` SHALL contain `StructuredExecutionHostOptions` plus one
`DurableResourcePoolOptions` with a validated `ResourceGovernancePartitionId` and copied pool
definitions. Startup rejects default partition identity, missing/non-positive values, duplicate
pool names, duplicate step-throttle types, and an incomplete durable provider role set. These
host safety values are required; v1 has no `WorkflowAuthoringOptions`.

The public node has no TTL, lease duration, expiry-backstop parameter, holder identity, or
renewal callback. Static requirements are copied and validated immediately at the fluent call.
A dynamic selector is deterministic and side-effect-free; the runtime MAY reevaluate
it after a crash before any selection commit, but it SHALL normalize and durably commit one
non-empty immutable request before the first pool mutation and reuse that committed value on
replay/retry.

After normalization and before queue, reservation, or provider mutation, every named durable
pool SHALL exist in the configured partition. A request containing one or more well-formed but
unconfigured names fails as non-retryable `ResourcePoolNotConfiguredException` with stable code
`WF-RESOURCE-POOL-NOT-CONFIGURED` and the complete missing-name set; the whole request creates no
queue entry, ticket, or operation. This applies equally to static and selector-produced requests,
so an unknown pool never parks indefinitely.

If capacity is unavailable, the acquisition wait persists until the atomic request is granted
or its exact owning path is canceled, fails, or terminates. The baseline public node has no
acquisition-timeout overload; an enclosing authored timeout may end its owner through the
normal cancellation/failure protocol.

The ticket owner SHALL be the requesting lexical lease-scope occurrence on its fiber.
Deterministic release occurs when that body exits normally or on causally definite pre-effect
failure/cancellation. A retryable step timeout, ambiguous submit, or recovered in-flight attempt
while the owner remains recoverable transitions to `AmbiguousHeld`, retaining the same
`StepOperationId`, `LeaseProtectionToken`, ticket set, provider generations, and reserved units.
A later retry cannot overlap a still-running prior body in the same process; host-loss recovery
requires CR-018 proof before protected retry. Retry success alone does not erase ambiguity.
Ambiguous scope exit, retry exhaustion, cancellation, workflow deadline, forced termination, or
abandonment transfers to `Quarantined`. Release or quarantine transfer SHALL commit before a
branch/item return, merge, parent continuation, or terminal progression.
`ContinueAsNew` is absent from the leased builder and runtime-rejected while any obligation is
owned, but is legal at a quiescent durable root after every lexical lease scope has exited.

### MG-063 Durable acquisition is atomic and ancestry-safe
A fiber requiring tickets from several pools SHALL acquire them atomically: the allocator
grants all or none; holding a partial set while waiting for the rest is forbidden. All
resources needed concurrently SHALL be requested by one node.

At most one live durable acquisition may exist along an active fiber's inclusive lease-scope
ancestry. A descendant cannot acquire while an ancestor scope is `PendingCommit`, `Held`,
`ReviewMarked`, or `AmbiguousHeld`;
dedicated leased builders therefore omit `AcquireResources`. Independent sibling fibers MAY
acquire independently. The compiler SHALL enforce the rule path-sensitively: mutually
exclusive `If` arms are analyzed separately; sequential same-fiber scopes are legal; one
lexical scope fully contained in a root `While` iteration is legal because it releases before
the next iteration; parent acquisition after a child scope/join is valid only after exact
release commits. All resources needed concurrently belong in one atomic request.

The runtime SHALL repeat the inclusive-ancestry check before queue or pool mutation for
hand-built, legacy, or stale compiled plans. It SHALL inspect both pending owned-lease records
and held active tickets; checking only a transient wait obligation is insufficient.
`ContinueAsNew` SHALL inspect pending, held, review-marked, ambiguous-held, and quarantined lease state for the
whole generation and reject before rollover. No point-acquisition or portable
`StepResult.AcquireResources` path exists in v1.

### MG-064 Ticket review, reconciliation, and pool operations
Ticket leaks are defended by an explicit per-pool review/reconciliation policy. A provider
`review-at` value is a **review deadline**, not a ticket-validity cutoff. A known runtime
deadline such as an external-job timeout MAY ensure review is scheduled no earlier than the
deadline plus a pool-owned margin, but no author supplies a resource TTL. Different pools in
one atomic request MAY schedule different review deadlines.

When a review becomes due, the system SHALL atomically record and signal the review mark as a
lifecycle/audit fact plus queryable state. Marking for review keeps the ticket capacity held and
does not advance waiters. A reconciler compares the exact lease obligation, tickets, owner
generation, and committed workflow state:

- an exact active or reconstructable owner remains held and may receive a later review time;
- a queued or pending-commit grant is preserved, confirmed, or cancelled only from causal
  owner evidence;
- a committed release or causally proven never-committed acquisition releases the exact whole
  obligation idempotently and records a recovered-release audit;
- a terminal owner releases only when the same causal history also proves required lease
  cleanup and protected work stopped (or an end-to-end fence makes the old work unable to use
  the resource); bare `Terminated` status is not that proof and remains reserved/quarantined;
- unavailable or `AmbiguousHeld` owner state remains reserved for operator action;
- an active owner whose expected ticket/fence is missing receives a typed `LeaseLost` outcome
  and MUST NOT continue or silently reacquire.

Every confirm, cancel, release, or reconciliation mutation SHALL compare-and-act on exact
ticket ID, `LeaseObligationId`, and provider ownership generation so stale cleanup cannot
release a successor occurrence. Holder-driven periodic renewal is not required and is absent
from the baseline. Automatic elapsed-time reclaim of a logically active owner requires a
separately approved, provider-certified renewal protocol **and** end-to-end fencing enforced by
the protected resource; renewal alone is insufficient.

Trusted in-process advanced host management SHALL expose
`IDurableResourceLeaseDiagnostics.EnumerateOutstandingAsync` plus token-targeted `GetAsync`.
Its immutable projections correlate the exact `LeaseProtectionToken`, workflow/definition owner,
generation/authored scope, obligation and confirmation states, defensively copied pool/unit/
provider-generation tickets, review marks/deadlines, quarantine time, and accepted confirmation
when retained. Enumeration includes queued, capacity-reserving, reconciliation-required, and
`LeaseLost` obligations, including crash-before-external-label cases; ordinary released/cancelled
history is excluded. This is a trusted diagnostic seam rather than ordinary application bulk
management. A remote adapter supplies authorization and redaction.

The runtime-created `LeaseProtectionToken` available inside a leased step context binds
protected external work to the exact obligation. A trusted host/integration reconciler MAY
submit caller-created idempotent `StopConfirmationId` through the advanced generic
`IDurableResourceLeaseRecovery.ConfirmProtectedWorkStoppedAsync` seam only after every
token-bound work item is terminal, absent after causally sufficient observation, or end-to-end
fenced. The serialized result matrix is normative and ordered. The runtime first evaluates
confirmation identity binding, then retained accepted-confirmation state, then current token
lifecycle; the first matching row wins:

| Token state | Result | Capacity effect |
|---|---|---|
| confirmation ID already bound to another token, regardless of target-token state | `ConfirmationConflict` | none |
| confirmation ID already accepted for this token, or token already released by another accepted confirmation | `AlreadyConfirmed` | none |
| live `PendingCommit`/`Held`/`ReviewMarked`/`AmbiguousHeld` lexical obligation | `NotConfirmable` | none; author scope still owns it |
| quarantined token, unused confirmation ID | `Released` | bind the ID and release exact tickets once |
| normally released, never existed, or retention-purged token | `TokenNotFound` | none |

Normal release racing confirmation SHALL serialize to one outcome: if normal release wins, a
later confirmation is `TokenNotFound`; if confirmation wins, later retry is
`AlreadyConfirmed`. Tombstones for accepted confirmations SHALL be retained at least through
the workflow/provider deduplication window. Elapsed time, workflow status, delete acknowledgement,
or infrastructure label alone is never confirmation.

`IDurableResourcePoolManagement` SHALL expose typed `ListAsync`, `GetAsync`, and idempotent
`ResizeAsync` using caller-stable `ResourcePoolOperationId`. `DurableResourcePoolSnapshot`
reports configured capacity, reserved units, resize debt, queued request count, and oldest review
deadline. `ResizeAsync` returns the closed `DurableResourcePoolResizeResult.Applied` or
`.Conflict` on success: first application persists `Applied`; exact same-ID/pool/capacity replay
with a stored response returns the originally recorded `Applied`. For a legacy binding genuinely
missing its stored response, exact replay returns the historical `Applied` only when the
validated latest full state is that same operation's own poststate and proves its original
response; otherwise it throws `InvalidOperationException`
explaining that the original response is unavailable, without append or mutation. Known changed
pool or capacity returns `Conflict` containing recorded and attempted facts and changes no state.
Current reads and fresh operation IDs remain available under the ordinary validation rules. Shrink never revokes reservations; debt is
`max(0, reserved - configured)` and blocks new grants until release/upward resize makes the next
request fit. `GetAsync` and `ResizeAsync` fail with `ResourcePoolNotConfiguredException` and code
`WF-RESOURCE-POOL-NOT-CONFIGURED` when the well-formed pool name is absent. `ResizeAsync` requires
positive capacity; zero or negative capacity throws `ArgumentOutOfRangeException`. Both checks
occur before operation-ID binding, aggregate append, waiter grant, or any other mutation. V1 has
no force-release API; unsafe metadata deletion is non-conforming.

### MG-065 Lease races and capacity accounting are exact
One request identity and the **single serialized resource-governance aggregate for the configured
provider partition** SHALL make grant versus owner
cancel/fail/terminal races choose one durable outcome. A canceled request cannot leave a ghost
grant; a concurrently granted set is committed to the still-active exact owner, released
exactly once before normal owner removal, or retained once in forced-stop quarantine. Release
facts preserve the acquisition's `LeaseObligationId`, instance, fiber, scope occurrence, ticket
IDs, pool names, units, and provider generation.

The winner lifecycle is exact. Cancellation committed while the obligation is still `Queued`
wins as cancelled-before-grant, reserves zero, removes its queue eligibility, and makes any later
grant command a stale no-op. If governance reservation commits first, the obligation is
`PendingCommit` and its exact tickets remain capacity-reserving; cancellation cannot relabel it
cancelled-before-grant or erase the reservation. Cancellation before workflow activation then
performs one exact compensating release because author code was never admitted. Cancellation
after activation follows normal causal cleanup: definite cleanup releases once, while possibly
live protected work transfers to capacity-reserving quarantine before owner progression. Restart
at any boundary preserves the winning state and delayed grant/cancel commands are idempotent
no-ops.

Capacity contribution is state-defined: `Queued`, `Released`, and cancelled-before-grant reserve
zero; `PendingCommit`, `Held`, `ReviewMarked`, `AmbiguousHeld`, and `Quarantined` reserve their
exact units. Before each grant, the serialized pool lane SHALL prove
that each affected pool's reserved units plus its proposed units do not exceed that pool's
configured capacity.
The only permitted `reserved > configured` state is explicit over-capacity debt created by a
downward operator resize. It cannot produce a new grant and is recomputed after exact release
or resize; an upward resize may reduce/clear it.

The global invariant is exact obligation/ticket/unit conservation and grant-time admission,
not equality of an `AvailableCapacity` snapshot before and after one release. Freed capacity MAY
transfer immediately to queued waiters. Exact pre-acquisition numeric restoration is required
only in an isolated no-waiter/no-resize test; contended tests instead prove exact ticket
release, unit conservation, and eligibility of the next waiter.

The aggregate SHALL own every configured pool, atomic multi-pool request, queue position,
reservation/ticket, review mark, resize operation, confirmation binding, and tombstone in the
partition. One expected-version append grants every requirement or none. The workflow/resource
handoff is an idempotent protocol: workflow commits the normalized pending obligation;
governance reserves all exact tickets; workflow commits activation; governance confirms active
ownership. Crashes leave capacity reserved until exact recovery completes or compensates the
occurrence. `IDurableResourceGovernanceStore` SHALL provide the authoritative latest
full-state record and version for recovery and atomically append at an expected aggregate
version. A failed append fence requires reloading the head before retrying. A provider that can append only per-workflow
streams is non-conforming for durable leasing.

`DurableResourcePoolDefinition.Capacity` is the immutable creation capacity stored with the pool
definition. `DurableResourcePoolSnapshot.ConfiguredCapacity` is the current capacity in the latest
committed state, including all accepted resize operations. On later startup, hosts compare name,
creation capacity, and `ReviewAfter` against the persisted creation definition; they never compare
host configuration with the current capacity and never overwrite it. Therefore a host
started with the original definition after a resize succeeds and preserves the resized capacity
and debt, while changing the creation definition fails startup even when the supplied value equals
the current resized capacity.

Certification SHALL expose exactly four friend-only post-commit barriers:
`WorkflowPendingObligationCommitted`, `GovernanceReservationCommitted`,
`WorkflowActivationCommitted`, and `GovernanceOwnershipConfirmed`. Each immutable barrier fact
contains partition, obligation, instance, generation, fiber occurrence, scope-entry occurrence,
protection token, workflow/governance versions, and every then-known ticket ID/pool/units/provider
generation. The barrier signals and blocks after its durable commit and before the next protocol
command, enabling deterministic host stop/restart without timing sleeps. Recovery SHALL preserve
equal ownership facts and create neither a ghost nor duplicate grant.

`ResourceGovernanceRecord.FromPersisted` validates one positive sequence, supported protocol
format, checksum, and copied payload. Current reads and restart validate the head partition
and its version/record agreement, then decode and validate one full state. A missing or bad
latest record at an established positive version fails before serving stale state or granting
capacity. PR-017 defines the available version and detection limit for legacy SQL Server state.
For explicit history inspection, `ResourceGovernanceStream.Create(version, records)`
rejects negative/mismatched version, null collection/entry, gap, duplicate, or reordering;
defensively copies the collection; requires version zero exactly when empty; and validates the
complete v1 sequence `1..Version`. `AppendAsync` copies one non-empty batch numbered exactly
`expectedVersion + 1..expectedVersion + count` and commits all or returns expected-version
`Conflict`; partial or empty append is non-conforming.

## Ephemeral host lifetime

### MG-066 Admission closes before shutdown cancellation
The host SHALL progress irreversibly Open -> Closed -> Stopping -> Completed.
ApplicationStopping SHALL establish only Closed from token state even if callback
notification is blocked. New/replayed/conflicting starts and compatible registrations
SHALL fail as host-stopping before serialization/mutation; preserve ordinary token/
argument and metadata-only static HostIncompatible precedence. A start SHALL own
host work from before input fingerprinting through any wait for its exact
StartIdempotencyKey reservation. Different keys SHALL proceed independently of
each other's reservations. A caller waiting for the same key SHALL recheck
admission before replay, conflict, or another attempt and SHALL reject at
Closed, subject to ordinary cancellation and error precedence. Queued pre-Init
starts SHALL reject at Closed; starts whose initialization admission already won SHALL
proceed normally and MAY publish Accepted during Closed. Accepted work SHALL retain
normal queries, new waits, commands, ingress, timers, retries/grants and retention.
Only public or engine-hosted StopAsync SHALL enter Stopping, closing first if needed.
Acceptance/abort SHALL elect at Stopping; only still-unaccepted losers SHALL be
caller-independently fenced with original-error/cancellation and terminal precedence.
Close SHALL establish admission closure independently of in-flight start
reservations and execution lanes and run no user code under its gate.

From Stopping, metadata-only original-ID not-found/identity/state-type mismatch
precedence SHALL remain. Otherwise new live GetInstanceAsync, snapshot/state/output
queries, output waits, cancellation/termination and ingress SHALL fail as stopping:
they can acquire runtime state/pins, decode, invoke callbacks/dependencies or commit.
Already admitted work SHALL finish with normal outcomes and stay joined. Passive
registered-definition handle identity lookup on an already-resolved registry and
previously detached caller values remain available. Closure SHALL NOT expire a key,
replace an ID, prove a start never ran or authorize effect-safe replay.

MG-070 additionally permits passive settlement observation on an already-issued
handle in Closed/Stopping, without a runtime lane, DI, payload pin or host obligation.

### MG-067 Completed means stable host-wide physical quiescence
Completed SHALL require stable zero after sealing every producer: pre-handle starts,
operations/lanes, root/branch/item attempts and capacity release, retry/resource/yield,
first cancellation dispatch/handlers, entered timers/dispatch/sweeps, commits,
notifications and cleanup handoffs. Successors SHALL own before predecessors release.
An empty registry, logical terminal, disposed timer or replaceable WhenSettled task
snapshot SHALL NOT suffice. Stopping SHALL admit only entered work and required
fences/cleanup, preserve immutable terminals and hold noncooperative physical slots.
Stop observers SHALL not wait for themselves; dependency-using handoffs remain owned.
After Completed no engine path SHALL create work, use DI/user code, arm timers,
dispatch diagnostics/notifications or commit. Live operations remain rejected even
for terminal retained results; metadata is frozen until ordinary owner disposal.
Pure validation/identity errors, passive definition-handle identity, detached values,
an existing handle's completed settlement receipt and cached Completed are allowed; the fast path SHALL not call TimeProvider or
create observation resources. Actual owner disposal releases already joined storage.

### MG-068 Incomplete reports ownership without claiming stop
DeadlineElapsed, ObservationCancelled and ShutdownFaulted SHALL be the exact reasons;
PendingWorkCount SHALL be a detached nonnegative obligation count, not instance/body/
thread/byte identity, and Incomplete SHALL retain at least one real/faulted proof
obligation. Faulted accounting/sealing SHALL fail closed. First asynchronous
cancellation dispatch, linked propagation and entered handlers SHALL stay owned;
repeating CancelAsync does not prove the first finished. Blocked handlers SHALL not
block an observer deadline inline. Throwing callbacks SHALL be contained, diagnosed
and settled without preventing independent progress. No deadline/fence/result SHALL
fabricate physical release. The owner SHALL retain actual DI dependencies. [NF-032]

### MG-069 Stop observations share one irreversible operation
StopAsync SHALL validate exact timeout ticks first (InfiniteTimeSpan or zero through
4,294,967,294ms), then public pre-cancelled token (no effect), then root disposal.
Admitted public/hosted calls start Stopping or join the shared operation; zero observes
immediately, infinite is explicitly unbounded, and finite monotonic budgets include
queued work. Hosted entry SHALL start Stopping even with an exhausted host token.
Decision precedence SHALL be accounting fault, stable completion, local cancellation,
then deadline. Admitted cancellation SHALL return Incomplete, never cancel the join
or other observers. Later observations can see actual completion; accounting faults
stay incomplete. Roots are independent; no observer/token/result history accumulates.
Hosted stop SHALL return only for Completed, otherwise throw the typed incomplete
exception. Exact signatures/validation are in doc 17 and PR-041.

### MG-070 Passive per-instance physical-settlement observation

WorkflowInstanceHandle SHALL expose nonvirtual ValueTask WaitForSettlementAsync(
CancellationToken cancellationToken = default); WorkflowInstanceHandle<TOutput>
inherits it. A receipt completes once only when its accepted ephemeral instance is
terminal and every owned attempt, cancellation handler, pending commit, callback
and final handoff is finished. Before success admission is sealed so later stale
trampolines cannot create work, use dependencies or commit. Reusable WhenSettled
epochs and nonterminal idle zero counts do not qualify. It is the physical predicate
used by retention, excluding additional query-pin and cleanup-success conditions.

Subscribe before recheck, never poll. Observers own no physical slot, payload pin
or host join obligation. Cancellation removes only local registrations, never work
or another observer. A pre-cancelled token wins before mode/proof checks. Durable
calls otherwise throw NotSupportedException without DI/provider I/O.

An issued receipt survives count/age retirement, key expiry and a replacement ID;
it does not resurrect payloads or need a global tombstone. Ordinary stale queries/
commands still report the original-ID not-found. Admitted output waits capture
the elected detached failure and original together before releasing their pin.
Closed and Stopping allow passive settlement without reopening live operations.
Completed and correct owner disposal allow the completed local proof with no DI,
codec, user, engine, timer, diagnostic or commit work; raw disposal manufactures none.

Per-instance proof does not authorize root/shared DI disposal or join detached
processes/I/O that a step did not await. Observe outside one's own still-owned
body/callback; awaiting its receipt prevents that body's return. A provisional
abort returns no accepted handle or receipt; retain resources through a step-owned/
external physical owner or a successful host-wide join. Local wait cancellation,
logical timeout and a start error never authorize early resource disposal.

### MG-071 Original exceptions are narrowly ephemeral

Both resultful output-wait forms SHALL expose the exact original elected single
business-step error in their existing wrapper's InnerException, per CR-014.
Failure remains authoritative and detached; its ExceptionType is nullable opaque
diagnostic text, never a matching key. Genuine aggregate parents, synthetic errors,
late losers and durable-produced failures have no invented live original. Never
persist or diagnose the live object graph; clear engine associations on recovery
or retirement. Caller-held exceptions remain valid and can retain application
objects. Multiple observers may share that original; use ExceptionDispatchInfo or
wrapping rather than resetting it with `throw inner;`. These two members are
contract-approved but implementation pending until the reviewed task 3 target.

## Control and physical evidence for MG-010/012, MG-054–058 and MG-060–071

A remote caller SHALL register an idempotent intent ordered against dispatch and outcome,
increment the control revision and persist a recovery wake. A mere intent cannot satisfy a
public reply. The owner SHALL commit CancellationRequested while cooperative work remains
and signal its token. Duplicates observe AlreadyRequested or AlreadyTerminal. An overriding
termination or workflow deadline fences at the next decision without joining user work.
A final election awaiting cleanup survives loss. Report Terminated only after publication.

For the current dispatch, preserve graceful rollback while locally live or reachable by
the unexpired activity record. Only the originating supervisor observing that dispatch,
observing controls and relaying cancellation may renew its activity window after revocation.
It cannot restore execution authority. Keep a due wake. Exact return, trusted process death
or both revocation and activity expiry permit logical cancellation after disposition.
Loss of contact alone leaves physical stop unknown. A previously fenced residual is no
longer the current step. Capacity-reserving quarantine precedes publication when submission
is uncertain. Neither a receipt nor session loss proves an external effect stopped.

A trusted supervisor may append an exact return receipt after revocation or termination.
Bind store, instance, boot, epoch, generation, operation, attempt and dispatch to the recorded
authorization. Under serialization reject substitution, deduplicate identical retries, wake
pending reconciliation and allow reread after lost replies. No result, workflow mutation or
resource release is authorized by this receipt.

An ephemeral owner retains actual local obligations through physical return. Stopping
transfers the absolute deadline before sealing ordinary callbacks, allows only control
and settlement, and keeps accepted output waiters pinned. Incomplete preserves dependencies
until the last joined task. Cancellation of a caller's observation changes only that wait.

### MG-080 Subscription wait snapshots

Return one ActiveWaitSnapshot per active occurrence at a coherent revision. Exact waits retain contract and correlation, have null SubscriptionName and an empty SubscriptionContracts list. A shared wait has a null EventContract, the declared SubscriptionName, every concrete contract ordered by ordinal event name then numeric version, and the resolved CorrelationId or null for any correlation. Both have one wait ID, authored location, registration time and optional deadline. Defensively copy member lists. Do not expose passive declarations as waits or mix wait rows with a different lifecycle revision.

### MG-081 Scoped dead-letter inspection

Under MG-014 the advanced Durable operator boundary SHALL provide IWorkflowDeadLetterStore with bounded QueryAsync, single GetAsync, RedriveAsync and ResolveAsync operations. Deny access by default. Derive application scope and actor from trusted authorization on every request, including retries. Check separate grants for metadata, protected payload or detail, redrive and resolution. Scope and filter before paging with a validated scope-bound cursor over immutable failure time and episode ID. Do not disclose out-of-scope existence. Default metadata includes direction, reason, safe routing coordinates, status, attempts, times, generation, revision and outcome history. Protect payload and sensitive details separately.

Limit the surface to accepted event deliveries and external workflow-event publications. Exclude application handles, workflow execution retries, continuations, DAG messages and lease quarantine. Preserve existing maintenance ownership for archival and physical removal.

### MG-082 Atomic redrive and resolution

A command SHALL bind a unique scoped request ID, current store incarnation, verified actor, one delivery and generation, expected revision, action, bounded reason and applicable safety evidence. After authorization and incarnation check, return the recorded result of an identical retry before testing current episode state. Changed key reuse conflicts. Serialize definitive decisions with audit and a command receipt. No failed transaction may leave a partial effect. Only one action can win on a given revision. Redriven means scheduled, never proof of consumption.

Resolve closes one open episode with reason and original outcome preserved. It cannot dispatch, consume, authorize purge, release unrelated references, edit a payload, start a workflow or alter instance state. Undeliverable, unresolved target and unsafe send cases permit only inspection and authorized closure of the failure. A correction requires a separate producer action with a fresh EventId and causal linkage.

## Protected settlement and reconciliation

### MG-083 Exact disposition of a lexical occurrence

This amendment refines MG-062–065. Preserve the four acquisition barriers. A selector failing before acquisition creates no grant. Withdraw exact queued demand on a winning cancellation. Compensate a reservation that won before cancellation but never activated. After activation apply the same exit rules to steps, waits, selectors, predicates, branches, items, controls and recovery. Review alone changes no capacity. A missing expected ticket during active execution follows the existing typed LeaseLost path and forbids further business entry or silent reacquisition.

For definite exit, persist the decision, close the original group once and require its matching ordinary release receipt before dependent publication. For unresolved external effects retain AmbiguousHeld while recoverable, then atomically transfer the complete group to Quarantined before or with dependent progression. Detachment retains every unit. Only the existing trusted confirmation or end-to-end fence for all token-bound work can release it. Preserve MG-064 confirmation precedence and idempotency. Detachment persists an obligation independent of any proposed confirmation ID. Recovery cannot issue confirmation on the strength of detachment, assume acceptance or retry an unaccepted candidate on its own. No live confirmation, elapsed-time reclaim or force release. Uncertain storage acknowledgement alone never selects quarantine.

A committed quarantine permits ordinary continuation, branch or item return, eligible merge and workflow or child terminal publication. It cannot authorize dependent reacquisition, rollover or reuse of the retained units. Preserve the predecessor until confirmed release. A different queued owner may already hold capacity after release. Verify exact tickets and conservation instead of requiring an empty pool.

When disposition cannot be verified, keep the original outcome private, the affected duty recoverable and the original evidence immutable. Distinguish a missing or inconsistent close receipt from active lease loss. Reconcile by exact identity and purpose. Reissue the same action only if ownership is intact, no conflicting receipt exists and current authority still permits it. A mismatch blocks the affected action. After bounded retries retain independently scheduled, low-rate read-only reconciliation. A probe finding a matching receipt SHALL automatically schedule completion by a current owner. Intact ownership plus authoritative absence of conflicting evidence and continuing permission SHALL automatically schedule a bounded retry of the same permitted action without operator intervention. Preserve the low-rate interval between unsuccessful retry batches across restart. Contradictions permit no writes to the disputed facts. Keep controls and unrelated work eligible. Only a current owner can resume the exact duty from verified provider facts. Privileged operators may inspect, recover access or initiate isolated recovery. They cannot fabricate proof, replace the election or bypass governance. Keep unresolved actions visible until verified. No public workflow status, poison episode or dead letter is introduced.

### MG-084 Hosted inactivity observations

Use `OperationalSweepInterval` for hosted operational observation and the associated scoped reservation maintenance sweep. Use `StuckDetectionThreshold` for hosted inactivity statistics and related diagnostics. An explicit statistics request SHALL retain its own threshold. Observation alone SHALL NOT authorize state changes. Preserve independent heartbeat, timeout, release, recovery and lifecycle requirements.

### MG-085 Passive Durable terminal observation

`WaitForTerminalAsync` SHALL observe only its bound Durable instance and return the detached `WorkflowInstanceSnapshot` of an authoritative committed terminal observation, preserving instance and definition identity, outcome and failure as in `GetSnapshotAsync`. Completed, Failed, TimedOut, Cancelled and Terminated are terminal. Pending, Running, Waiting and CancellationRequested are nonterminal. The observer SHALL NOT drive execution, acquire authority, issue control commands, acknowledge deliveries, extend retention, require typed output decoding or wait for physical cleanup. A start can return before registration. A request acknowledgement does not guarantee terminality. An inline rejection retains its existing exception behavior. A rejection committed by a later worker is observable in the failed snapshot.

Subscribe before the first authoritative read, including for a previously terminal instance. Serialize reads per waiter. After each completed nonterminal read schedule the next authoritative read within one second subject to scheduler and provider availability. Matching local hints may wake it earlier. Coalesce signals without catch-up bursts. Hints never establish state. Cover commits before subscription, during a read and between reading and suspension, including remote commits with no local hint.

Caller cancellation, observing host stop or owning service provider disposal SHALL cancel the affected observation, signal its in-flight read and prevent further reads. Check cancellation before reading and again before selecting the returned snapshot. Cancellation observed then wins. Later cancellation cannot revoke a selected result. Preserve the caller token for caller cancellation. Caller cancellation SHALL NOT cancel the workflow or another observer. Release subscriptions, timers and linked cancellation resources on every exit once the outstanding read returns. A provider that delays cancellation may delay return. Missing projection SHALL raise `WorkflowInstanceNotFoundException` on any probe. Propagate other query failures without implicit retries.

### MG-086 Confirmed release and workflow visibility

A trusted confirmation SHALL preserve MG-064 precedence. A verified provider acceptance identifies the winner and releases the original tickets at most once. When execution ownership blocks workflow publication and durable repair is established, the winner SHALL receive `Released` and eligible replay SHALL receive `AlreadyConfirmed` without waiting for that owner to yield. A competing token bound to the supplied ID retains `ConfirmationConflict` precedence. Acknowledgement does not imply immediate checkpoint visibility. Uncertain acknowledgement permits safe retry using the same ID and token. Cancellation does not undo a committed release. No failed read or unproven acceptance can manufacture success.

## Ordinary execution resources

Validate immutable resource profiles at host registration. Reject incompatible workers before installation or claim. Local counters belong to one host and reset on replacement. Distributed counts survive replacement. Report faults, capacity, oldest eligible age and possible residual work separately.
