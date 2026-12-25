# 6. Durable Execution Requirements (DU)

Scope: everything the durable execution mode adds — persistence, the recovery model,
rehydration, crash safety, versioning, inbox/outbox, retention, and multi-node direction.
Durable mode changes **guarantees**, not business semantics.

## 6.1 Mode contract

### DU-001 Durability is explicit
The v1 provider support tiers are defined in PR-040. Both relational stores SHALL retain the durable correctness obligations below.
Durable mode SHALL be active only when a persistence provider is configured. Ephemeral mode
SHALL be an explicit, honest mode: instances are lost on process exit; durable rehydration,
durable waits/timers, durable history, and post-restart inspection are unavailable and
absent from ephemeral-facing APIs where practical. Requests for durable-only behavior in
ephemeral mode SHALL fail fast with clear diagnostics.

An in-memory implementation of durable ports MAY support development, tests, and executable
documentation, but SHALL be named and documented as non-restart-durable, SHALL emit a clear
startup diagnostic outside explicitly selected development/test use, and SHALL NOT appear in
production-readiness examples.

### DU-002 Feature matrix is explicit
The product SHALL publish a feature matrix declaring, per feature, its availability in
ephemeral and durable workflow mode. Deferred semantic kinds are not v1 matrix axes and expose
no placeholder members. Silent downgrades are non-conforming.

The normative DU-002 matrix and signature baseline is
[document 17](17-selected-mode-capability-matrix.md).

## 6.2 Recovery model (accepted architecture)

### DU-010 Hybrid event-sourced core
Durable execution SHALL use a hybrid event-sourced model:

- **Append-only per-instance event stream** of workflow facts is the write-side source of
  truth.
- **Checkpoints** materialize aggregate state at a stream version; recovery = load checkpoint
  + replay stream tail. Replay-from-genesis is never required for routine operation.
- **Projections** derived from committed events serve queries and routing (instance
  summaries, active waits, accepted-event audit, history, typed outputs, and DAG lineage).
- **Hot memory is a disposable cache** of stream + projections.

Rationale: this satisfies crash safety, restart-safe dedup, queryable metadata, durable wait
ownership, DAG lineage, history-pressure control, and execution ownership
better than mutable-snapshot-only persistence, while checkpoints avoid pure-replay costs.

### DU-011 Command → events write path
Every instance mutation SHALL be requested as a command and processed as:
receive command → resolve/create instance → load checkpoint + stream tail → rebuild aggregate
deterministically → decide new events → append with expected stream version → update
inbox/outbox/projections within the same durability boundary or a clearly defined
transactional chain. Commands are not durable truth; events are; projections are derived
truth.

### DU-012 Engine facts, not business event sourcing
The engine SHALL event-source its own orchestration facts (started, version-bound, step
entered/succeeded/failed, wait registered/matched, event accepted/consumed/duplicate-
  discarded, timer scheduled/fired, branch started/completed, join satisfied, completed,
  failed, and deleted). Business state SHALL remain a typed mutable model
inside the aggregate, persisted materialized in checkpoints. Users SHALL NOT be forced into
domain event sourcing.

### DU-013 Deterministic rehydration
Rehydration SHALL be deterministic for the same durable inputs, require no prior in-memory
references, and be possible after complete host loss. Inputs: checkpoint, stream tail, wait
records, definition identity/version/structural fingerprint, and the fixed codec format. Output:
an activation ready to resume from the last committed point. Opaque code compatibility is
established by `DefinitionVersion`, not by fingerprinting code.

## 6.3 Crash safety and consistency

### DU-020 Committed state only
If a crash occurs mid-transition, recovery SHALL restore the last committed durable state
only; no partial mutation is ever observable (extends CR-043).

### DU-021 Safe-boundary persistence
Critical persistence and runtime-owned outbound-record creation SHALL happen at safe transition boundaries before
suspension/eviction — never in shutdown or deactivation hooks (best-effort cleanup only).

### DU-022 Serialized execution across processes
Each advancement SHALL require a live DU-060 grant. The provider SHALL check boot, epoch,
expiry, control revision, pending intents, generation, position, workflow and attempt deadlines,
exact dispatch or obligation and expected stream version under the same exclusion as mutation.
A delayed write after takeover fails even if the version is unchanged. An already serialized
commit stands. Reconcile an unknown reply by exact decision identity before any reentry.

## 6.4 Inbox / outbox

### DU-030 Inbox (restart-safe pre-wait ownership and dedup)
Durable ingress SHALL atomically record every accepted external event before a matching wait is
required. Global `EventId` binds the full normalized-envelope fingerprint before route evaluation;
fanout adds stable per-target ownership under one membership snapshot. Records progress through
pending/received, applied/duplicate, or observably poisoned terminal states. Restart and host
replacement MUST NOT lose, duplicate, or silently expire an accepted event.

### DU-031 Outbox (consistent runtime dispatch)
Runtime-owned continuations, lifecycle/status messages, timer work, internal DAG child-start
commands, and workflow-authored outbound events SHALL be derived from committed workflow facts as
durable outbox records in the same commit boundary. Every accepted operation that makes an instance
runnable SHALL commit its continuation in that boundary even when the accepting host lacks the
definition. A workflow-authored `Publish` SHALL commit its fixed-codec public event in that same
boundary.

### DU-032 Asynchronous at-least-once dispatch
Dispatch SHALL be asynchronous, retryable, and at-least-once after commit. Public `workflow-event`
records SHALL reach only `IWorkflowEventDispatcher.DispatchAsync(WorkflowOutboundEvent, ct)` with
closed success/retryable/permanent outcomes. Internal continuation/provider records SHALL use the
internal dispatcher path and SHALL never cross the public event boundary. Retry reuses the committed
identity; cancellation releases the claim; permanent failure records stable poison detail. The
dispatch pipeline SHALL retain manual dispatch, automatic background pumping, poison/failure
handling, retry-delay strategy, and observability hooks for both application and internal paths.

### DU-033 One store, disjoint dispatch kinds
One logical provider outbox SHALL retain every approved record kind, while selector-aware claims
partition public workflow events from internal continuations and other host/provider work. The
public dispatcher never receives internal records, and the internal pump never claims public
workflow events. Uniform storage does not collapse these application and runtime boundaries.

## 6.5 Versioning of long-running instances

### DU-040 Version binding
Every durable instance SHALL be permanently bound to `DefinitionId` + `DefinitionVersion`,
compiled-format version, fixed codec format, and deterministic structural plan fingerprint,
recorded as early durable facts at start. Version and fingerprint SHALL be visible in snapshots
and projections.

### DU-041 No silent corruption
When a definition changes while instances are active/suspended, existing instances remain on
their bound identity/version/fingerprint. Registration of the same identity/version with a
different **structural** fingerprint SHALL fail with a typed conflict. Selector, projector,
merge/output body, step configuration, DAG mapping logic, and external-request construction are
opaque to v1 hashing, so changing any of them SHALL use a new version and side-by-side
deployment. Silently deploying changed opaque behavior under the same version is
non-conforming even when the structural fingerprint is unchanged.

### DU-043 Typed output commits with completion
A successful durable root `End` SHALL serialize and commit its declared typed output, optional
fixed `WorkflowOutcomeName`, final state checkpoint, and terminal fact atomically. A crash
cannot expose completion without output or output without completion. Resultless definitions
have no phantom output payload. Typed outputs are available to typed handles and internal DAG
dependency mapping without exposing child business state.

### DU-042 Continue-as-new
Long-lived durable root workflows SHALL expose `ContinueAsNew(replacementState)`. The winning
commit starts a new generation under the same `InstanceId`, definition identity/version,
structural fingerprint, original `CompleteWithin` absolute deadline, and documented lineage,
using the supplied fixed-codec-normalized replacement root state and a fresh execution position.
It is legal only at a quiescent root after every lexical lease scope has exited; it never clears
waits, tickets, quarantine, or other owned obligations implicitly.

## 6.6 Retention and cleanup

### DU-050 Separated policies
The product SHALL separate: active-memory eviction, durable retention, archival, and hard
deletion. Terminal instances leave memory quickly but remain durably inspectable per
retention policy (e.g., keep failed longer than completed; archive after N days; delete after
M days).

### DU-051 Safe purge/archive is a deferred public capability
Provider retention and physical cleanup SHALL never remove active instances, live continuation/
inbox/outbox references, lease obligations, confirmation tombstones, or required audit state.
Public `Archive` and `Purge` commands are deferred and have no v1 handle, fluent selection,
alias, or placeholder. Their future amendment must define reference safety, authorization,
retention policy, and provider certification before exposing application/operator commands.

### DU-052 History pressure visibility
Stream length, checkpoint lag, outbox backlog, and payload-size pressure SHALL be observable
through operational statistics before they become outages.

## 6.7 Idempotent start

### DU-053 StartOrGet
Both typed definition-handle families SHALL provide
`StartOrGetAsync(input, StartIdempotencyKey)`: compatible reuse returns the existing instance
instead of creating a duplicate. `StartIdempotencyKey` is distinct from
`InstanceId`, `DefinitionId`, and step-operation identities; it is encoded as one scalar string,
uses exact ordinal case-sensitive equality, and rejects default/whitespace/surrounding
whitespace. The repository baseline keeps one provider-global key
namespace across definitions; changing that namespace requires an explicit migration decision.
Every provider SHALL enforce the same equality even when its default collation is
case-insensitive. The durable binding also records definition identity/version, structural
fingerprint, and `PayloadFingerprint` of the exact fixed-codec input bytes. V1 uses the
nonreplaceable System.Text.Json-based format identifier `orcacore-json-v1`; every host validates
the supported type graph at registration and the same supported graph/order produces the same
bytes. Authors SHALL normalize unordered sets/maps before crossing the boundary. Changing the
codec is a future format migration, not a provider registration option. Reuse through another
definition/version or with a different structural or payload fingerprint
returns stable `StartIdempotencyConflict` and never returns an incompatible instance through
the typed handle. Durable mode persists the binding across restart; ephemeral mode preserves
the same matching semantics while its instance remains retained, without claiming restart
survival. MG-058 defines atomic ephemeral instance/key retirement and fresh execution after
expiry; a returned start result does not reserve output-wait admission (MG-057).

### DU-054 Explicit host-scoped registration
Definition registration SHALL be an explicit host-scoped operation through
`IWorkflowDefinitionRegistry` and SHALL return a typed definition handle whose
`StartOrGetAsync` method infers input/output types without phantom generic parameters. V1 has no
start-by-raw-identity overload, so start cannot register a definition as a side effect.

### DU-055 Split-host continuation contract
Every accepted event delivery SHALL atomically record deduplication, the delivery outcome, and
an at-least-once continuation handoff. A definition-owning host MAY progress inline; a
definition-less callback host records the accepted delivery and leaves progression to a
definition-owning pump. The application receives the exact `WorkflowEventAcceptanceResult` from
EV-012; it does not depend on or observe whether progression happened inline.

### DU-056 Stable identity for bounded external API calls
A durable business-step context SHALL expose one runtime-created `StepOperationId` for its
logical visit and a separate positive `AttemptNumber`. `AttemptNumber` is the ordinal of one
durable retry-policy attempt, not a count of physical CLR invocations. Before the first physical
invocation of that attempt, the runtime SHALL commit the operation ID,
attempt ordinal, any absolute attempt deadline, and the in-flight dispatch marker. If a host is lost before a winning transition
commits, recovery checks controls, deadlines, the journal and protected stop evidence first.
Permitted redispatch uses a fresh physical ID and the same attempt coordinate without consuming another `maxAttempts`
slot or resetting its deadline. Only a committed retry transition after a retryable failure or
timeout advances `AttemptNumber`; consequently `maxAttempts = 1` still permits at-least-once crash
replay of attempt one but permits no second policy attempt. The operation ID survives retry,
timeout reconciliation, replay, expected-version conflict, process replacement, and competing
drivers; a new loop visit, item, branch, or continue-as-new generation receives a new ID.
Application adapters MAY use that ID to implement idempotent create-or-observe calls. OrcaCore
guarantees stable identity. At-least-once invocation assumes continued eligibility, recovery
and any required stop evidence. A fenced dispatch can expire before entry. Effects may be
absent or repeated.

An external watcher reports a normalized event through the ordinary typed event-delivery
surface and reuses one caller-stable `EventId` for redelivery of the same logical report.
Inbox deduplication and DU-055 progression apply regardless of which host accepted it. Public
`RunExternalJob`, `ExternalJobKey`, `ExternalJobId`, job-specific completion/failure methods,
and job-system policy types are deferred; no v1 runtime facade or protocol placeholder exposes
them. Kubernetes/AWS/job integration belongs to an outward companion project (PR-005, JS-003).

## 6.8 Durable host distribution

### DU-060 Ownership model
Create one authority record per store incarnation and stream InstanceId. Bind the governance
partition immutably and reject incompatible writers. Every acquisition, including same-host
reacquisition, increments an unreusable epoch. Compare revision and authoritative provider
time after locking. Expiry is exclusive. Persist a time floor or retire the epoch before
reporting expiry. Never revive on clock rollback, compaction, rollover or release. Isolate
old writers and establish a fresh store incarnation on restore.

Renew only a responsive owner observing controls. Uncertain authority stops dispatch and
signals local attempts. Never hold provider locks over user work. Persist recovery wakes and
scan abandoned in-flight work independently of pump claims. Cold waits release the grant.
Distribution is per instance and allows concurrent unrelated workflows. One shared InMemory
store provides only development scope.

For DU-020/021/030–032/053–056, compatible start replay, callback-only ingress and outbox
delivery preserve their distinct atomic identities. No claim authorizes execution. Durable
acceptance includes the routing or start obligation. A definition-less host leaves a wake
for a compatible peer. The current owner verifies the exact staged definition and plan at
first lookup before entering business code, including cold and DAG child activation.

## 6.9 Durable inspection

### DU-070 Queryable durable metadata
Hosts SHALL maintain queryable durable metadata/projections by status, definition, version,
wait state, correlation, and timestamps without business-payload deserialization, across hot
and cold instances uniformly. V1 application handles expose the exact per-instance snapshot,
last committed root state, active waits, and typed successful output from document 17; broad
list/filter/statistics queries remain a host/operator projection concern until separately
approved.

### DU-071 Durable history projection, public query deferred
The durable stream SHALL retain or project enough ordered facts for host/operator debugging and
provider certification. The exact retention depth remains provider/host policy as tracked in
[document 13](13-phasing-and-open-questions.md#132-open-questions-to-resolve-during-implementation).
A public application `GetHistory` member is deferred and SHALL NOT appear in v1; telemetry and
advanced operator tooling may consume provider projections without enlarging instance handles.

### Durable DAG implementation status

The [run store](../../src/OrcaCore.Durable.Hosting/Dag/DurableDagRunStore.cs) reads checkpoints and
discovers recoverable runs. Providers share the [run history reducer](../../src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunStateReducer.cs).
See [qualification scope](12-acceptance-criteria.md#durable-dag-implementation-status).

<details>
<summary>Historical approval record — implementation status at the time of review</summary>

<!-- dag-run-contract-proposal:start -->
#### Durable DAG run contract: reviewed source slices checkpointed (2026-11-15)

DU-010/011/031/032/033/070: immutable run graph/input, admission/outcome/cancellation facts, checkpoint/index and related notices append atomically through IWorkflowEventStore.AppendAsync(ProviderCommitBatch). One outbox owns all kinds; host-local dictionaries never acknowledge durable authority.

Full exact independently approved contract: [Task 1.1 RC-3](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-3-remediation-2026-10-05.md), with its exact API catalog. Earlier contract links below are rejected history. Approved RC-3 checkpoint e6802a3 / evidence 578593e. The four-block canonical transition is independently approved and checkpointed at 1770b2b, evidence 18bf865, activation 89e3b18. Final qualification remains incomplete.

Rejected RC-1 predecessor (resolved lease parts retained by RC-3): Dag.Hosting owns admission/mapping coordination; Durable.Hosting owns bridge-only lease access and role-free committed child-join/cancel coordination. Provider FIFO grants one bounded mutation turn (5s lease, 15s absolute cap), then release before idle/child/capacity waits. New arrivals cannot starve prior joins/cancellation. Expired boot-host observer hints have bounded cleanup; compact changed-node events retain one current full checkpoint, not a full snapshot per event. The earlier linked contract is the rejected predecessor; the superseded rejected contract/API catalog was [RC-1 remediation](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-1-remediation-2026-10-04.md). No source, canonical sync or new friend is claimed.

Rejected RC-2 refinement (2026-10-05; superseded by RC-3 below): read/decode/evaluate/normalize immutable inputs outside all lease turns; retain one physical evaluation per node/host and completed receipts across unrelated version conflicts/capacity deferral. Short commit turns only recheck and append. No mapper time budget or expiry failure exists. Exact operational pressure/gauges, provider production/test clocks, same-host FIFO outcomes, explicit captured host-limit parameter, reachable DAG-role cancellation and StartAuthorized-only persisted state were in the rejected RC-2 successor. DG-P19–21 require real-storage evidence before source approval.
RC-3 approved contract (2026-10-05): MaxConcurrentNodes remains ONLY the PER-RUN child/start-intent ceiling, never a host-global mapper pool. The distinct internal DagEvaluationParallelismPerRun=1 uses dedicated isolated run lanes and fair round-robin dispatch; a stuck mapper retains its own lane, not another run's permit. Evaluate only the lowest Ready ordinal in the free child window, zero look-ahead, one evaluation OR receipt/run/host; successful admission rechecks authored order under the fence, never mapper-completion order. Cross-host evaluation duplicates are allowed one/run/boot host. A newly Ready lower node invalidates a higher speculative receipt to avoid single-host order deadlock; capacity/time/unrelated versions do not. Non-success joins transitively block descendants. Ready hints ack bounded local wake acceptance before mapping and continuous wrapping discovery recovers acked/lost/poisoned hints. DG-P22–24 retain their full real-storage ordering, isolation and wake/death criteria; the checked-in evidence is scoped to the assertions it runs. Docs 08 CP-025/027, doc 12 AC-609/611/617 and doc 17's distinct-limit taxonomy keep their existing obligations. No mapper exactly-once promise, new option or friend is introduced. The four reviewed blocks are canonical at 1770b2b.

Transition addendum: [1.3/1.4 P3 dispositions](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-3-1-4-rc-3-transition-addendum-2026-10-05.md). Mapping may be evaluated once per run/boot host on competing hosts and after the named precommit invalidation; no exactly-once mapper invocation is promised.


Checkpointed internal slices: typed identity and provider persistence (c93411e, f62b0aaf), pumps (2fd7a7d), bridge/scheduler (e955f3a) and scheduler/schema follow-up (3f6d11bf). The registry remains ApprovedPending: full certification and public Task 8.6 are not complete. See the [Task 2.4/3.1 evidence inventory](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-2-4-3-1-source-evidence-closeout-2026-11-15.md).
<!-- dag-run-contract-proposal:end -->

</details>

## Runtime correctness clarification

### DU-013a Position facts fence checkpoint changes
Every committed execution-envelope change SHALL advance the optimistic workflow stream version. Yield and fiber failure SHALL append `WorkflowExecutionPositionChangedEvent` atomically with their checkpoint, even without another fact. Providers SHALL round-trip the new discriminator with all inherited workflow-event fields and preserve checkpoint parent/root lineage through replacement and null clearing. The original 21 workflow mappings and their bytes and the separate DAG framing remain unchanged. The twenty-second workflow mapping is additive; matched protocol/provider binaries and fresh/reset stores are the qualification target. No mixed-version rollout or applied-migration compatibility is implied. See DR-012a and the exact advanced declaration in document 17.

### DU-080 Durable schema catalog and read barrier

Within a store incarnation, providers SHALL persist one immutable manifest per definition ID and version, with mode, structural fingerprint, format identities, readable schemas, contract digest and trusted event references. Store no executable code or sample values. Before returning handles, compare or bind every workflow and concrete event in an atomic registration batch under ordered keys. Direct, staged, lazy and DAG registration SHALL share this rule. A losing batch installs nothing. Lost success replies SHALL permit exact replay.

Pin the verified references on start bindings, events, execution envelopes, outbox, results and DAG child bindings. Validate the original contract before materializing input, checkpoint, resume, output or terminal state, including rollover. A cache is valid only for that binding, boot and incarnation. Restore invalidates every cache. Reject missing or corrupt proof before decode. Never derive CLR activation from stored strings. Keep byte round-trip checks. Start-key comparisons include input schema. Preserve the requested input schema for a pending start without locally loading the definition.

### DU-081 Selection precedes claims

Filter business execution, target decoding and workflow-event dispatch using the local verified capability set before ordering, limiting, locking or claiming. Include pending starts, cold and inline execution, retries, expired-owner discovery and repair. Require the exact definition, manifest, format, role, partition and outstanding nominal readers where applicable. A pre-instance intent needs its exact requested definition version and subsequent authoritative input comparison. An outbound claim needs its own verified concrete writer. A callback may accept known events without the target executor. Revalidate on entry and use the fenced grant or exact dispatch claim on commit.

Absence of local support SHALL defer to a capable peer without consuming retry or poison budgets, abandoning the last wake, mutating the accepted identity or imposing a store-wide delay. A projection is a selection hint. Preserve bounded independent repair from authoritative facts when it is missing. Only affirmative evidence of permanent invalidity may make missing-binding work poison. Local unavailability is never such evidence.

### DU-082 Recoverable event obligations

During typed subscription rollout the provider SHALL allocate a stable store-scoped identity for every independent accepted obligation including an unbound reply, fanout reservation or start route. Bind the original order, event identity, immutable envelope and schema references, route, cause, correlation and known target. Append each previously unknown instance, declaration or exact wait binding at most once as ordinary routing proves it. For external workflow publication preserve the original outbox record ID, committed envelope and trusted destination evidence where available. Unproven destinations cannot be administratively resent.

Keep revision, generation, claim and attempt evidence, original bindings, timestamps and final dispositions across recovery and cleanup. A poison transition SHALL atomically release active delivery capacity once and open one independently auditable episode per delivery generation. Keep poisoned generations terminal. A new authorized redrive creates a distinct generation on the same obligation under PR-081. Retain previous failure counts and start a new bounded budget. Do not recapture audiences, reuse a sibling receipt, restart the workflow or relabel a resolved failure as a successful delivery.

At failed exclusive handoff or poison, save the original candidate instance, WaitId and wait revision only in a transaction that verifies the exact instance owner and wait. Missing proof precludes administrative replay. Never fabricate a historical WaitId by looking up a route later. This evidence does not reserve an ordinary wait.

### DU-083 External publication retry budget

Qualify DU-032 for external workflow-event records only. Persist a positive finite failure limit at publication. Manual and automatic dispatch share a per-generation count across restart. Count each committed retryable adapter outcome or non-cancellation adapter exception exactly once for the exact attempt. Below the limit apply durable backoff. At the limit or on permanent failure commit poison and the open episode atomically. Only authorized redrive starts a fresh counter with the same limit. Never charge claims, deferrals, contention, cancellation, failed provider commits, unconfirmed sends or stale or duplicate settlements alone. Record possible entry before invoking the dispatcher and preserve uncertainty across cancellation, lease loss and restart. Ordinary ambiguous retries retain their EventId. Administrative resends additionally obey PR-081.

## Recoverable protected decisions

### DU-084 Evidence and settlement across ownership changes

This amendment extends DU-056 and DU-060. Bind evidence to the original store incarnation, governance partition, instance, generation, fiber, lexical entry, obligation, holder, token, normalized request and complete acquired ticket set including pool, count and provider generation. Bind each invocation to its original grant, boot, operation, ordinal, physical dispatch and applicable deadline. Retain these bindings across suspension, replay and handoff. No entry or grant is invented for an earlier stage.

Under the current grant, control and expected workflow version, commit the outcome classification and evidence with the retry coordinate or the uniquely identified exit intent before retiring the prior attempt. Persist any outstanding external lifetime with the successful step transition or dynamic wait registration before clearing step policy. Retain earlier unresolved effects for the whole occurrence. Commit the appropriate independent wake in the same transaction. A delayed return under the original identity can settle only that invocation's physical accounting. An unacknowledged outcome requires authoritative tail and receipt reconciliation before retry. Never repeat a body solely for a lost acknowledgement.

Persist the local result or workflow election, outstanding duties, predecessor dependencies and bounded repair schedule. Keep unfinished work discoverable without the original caller, worker, pump claim or a new event. A replacement SHALL revalidate current controls, workflow version, grant, exact occurrence and all required evidence. Preserve original deadlines and suppress prohibited business entry. Completion of one duty cannot discharge another. Retain the evidence while referenced by any live duty, blocked successor or unresolved effect and through the applicable replay, audit and deduplication windows. Refuse premature purge, compaction or rollover.

### DU-085 Local execution and portable continuation

Ephemeral instances SHALL remain process-local. Durable execution SHALL prefer a responsive eligible owner while the current turn permits local progress. A Durable instance SHALL have at most one live business execution authority with cooperative local fibers. A cold wait SHALL release its grant after commit. Resumption MAY occur on another compatible host after a safe handoff under DU-060. Placement SHALL NOT require peer communication, host pinning or a DAG for standalone instances. A DAG MAY distribute independent child instances across hosts. A helper handling controls, events, notifications or cleanup SHALL NOT gain business dispatch authority from that role.

### DU-086 DAG execution history and materialization

For a retained DAG run, the complete committed typed stream through a trusted head SHALL determine the canonical execution snapshot and derived node fields. The provider SHALL retain creation and every subsequent version together for the supported replay lifetime. Preserve compact records, one current checkpoint and the existing atomic append. Ordinary reads SHALL continue to validate the current checkpoint. A verifier SHALL validate the pinned store and run identity, contiguous sequence, typed record coordinates, operation groups, receipt bindings, final closure and canonical digest using the append reducer. A missing or untrusted anchor, incomplete history or incompatible version SHALL preclude repair. Replay SHALL NOT execute business code or recreate independent operational facts. This does not alter workflow envelope recovery, application history APIs or permitted whole-run retention.

### DU-087 Continuation grouping preserves delivery evidence

Every runnable commit SHALL retain its own durable continuation obligation under DR-034. One bounded local visit MAY cover multiple eligible attempts for one trusted workflow instance. Each attempt SHALL retain its identity, lease, retry timing, original worker settlement context and conditional disposition. A grouped claim SHALL NOT authorize execution, alter the committed position, extend a segment, multiply the drive failure count, consume a successor or suppress control, takeover or protected cleanup. Preserve all existing owner, capability, stop, replay and protected-effect checks. Reconcile terminal state under the existing authority before acknowledging a conclusive no-op.

### DU-088 Operating policy follows the worker

The worker SHALL use its frozen local operating policy for new decisions. Host replacement SHALL preserve current execution authority, committed obligations, prior dispositions, active leases, recorded eligibility times, failure counts and external workflow publication limits. A setting change SHALL NOT be a workflow version, a compatibility signal, a source of execution authority or an excuse to replay a completed effect. Apply DR-087–089 and PR-086–087.

### DU-089 Confirmation repair follows execution authority

Fresh and retained confirmation receipts SHALL use one repair decision. Preserve the verified provider result across workflow version changes. On live owner contention with matching pending repair, stop inline publication without repeated conflict retries. Revalidate after a stale version or ownership transfer and recognize an already completed matching closure. Only the current fenced owner can publish under the expected workflow version. Stop elections retain priority. Recovery SHALL preserve terminal state, dependent admission rules and the original complete grant. Unresolved or inconsistent evidence prohibits speculative closure.

## Ordinary execution resources

For an ordinary bound step commit the attempt and dispatch authority with admission, or park with no fresh attempt or deadline. Resolve a lost reply by decision identity. Freeze distributed renewal only at an irreversible publication fence. No ordinary transition settles protected work.
