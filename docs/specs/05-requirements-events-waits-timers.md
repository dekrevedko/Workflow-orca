# 5. Events, Waits, and Timers Requirements (EV)

Scope: the event model, routing, active-wait matching, accepted-event deduplication, wait semantics, and
time-based waiting. These are core runtime semantics in **both** modes; durable mode adds
persistence guarantees (see document 06).

## 5.1 Event model

### EV-001 Canonical event envelope
A durable inbound event SHALL be represented by `WorkflowInboundEvent`: one contract name/version,
a globally unique caller-created `EventId`, required `CorrelationId`, optional causation `EventId`,
non-default UTC occurrence time, fixed-codec payload, and one closed `WorkflowEventRoute`. The route
SHALL be direct instance, correlation, definition fanout, start-or-deliver or subscriptions (EV-010). Application code
supplies the transport-independent envelope but never provider record identities, wait/fiber/scope
identities, or continuation details.

### EV-002 CorrelationId as request-reply identity
`CorrelationId` SHALL be treated as the identity linking a wait to its response across the
full cycle: outbound request carries it, the external system echoes it, the response event
matches on it. APIs and docs SHALL use the name `CorrelationId` consistently.

### EV-003 Exact event contract identity
Authoring, `StepResult.WaitForEvent`, event envelopes, application routing operations,
correlation indexes, and active-wait projections SHALL use `WorkflowEventContract` for each concrete member. Its identity
consists of `EventName` and `EventContractVersion`. Names use exact ordinal, case-sensitive
equality and versions must have the same positive integer value. `EventName.Create(string)`
rejects leading or trailing whitespace. Providers SHALL certify equivalent lookup behavior
regardless of database collation. No implicit string conversion or parallel raw-string
overload is permitted.

## 5.2 Routing (how events reach instances)

### EV-010 Five self-routing durable routes
`IWorkflowEventIngress` SHALL accept exactly five route variants:

1. **Direct** — one `InstanceId`;
2. **Correlation** — one `(DefinitionId, WorkflowEventContract, CorrelationId)` wait route;
3. **Definition fanout** — the complete current persisted nonterminal target set for one
   `DefinitionId`, snapshotted atomically on first acceptance and reused on redelivery;
4. **Start-or-deliver** — exact `DefinitionId`, `DefinitionVersion`, `StartIdempotencyKey`, and
   fixed-codec workflow input distinct from the event payload.
5. **Subscriptions** — matching shared interests with an optional exclusive reply definition (EV-071).

An empty fanout snapshot is valid. Instances created later are excluded. Start-or-deliver SHALL
atomically reserve or reuse a compatible pending start intent and reject incompatible bindings
before any inbox ownership is created.

### EV-011 Correlation index
The engine SHALL maintain a unique correlation index over active exclusive waits keyed by
`(DefinitionId, WorkflowEventContract, CorrelationId)`. Registration of a second active exclusive wait for that key,
including a second wait for the same key within one instance, SHALL fail deterministically with
`AmbiguousWaitRegistrationException` before parking or changing the index. The index is updated
on wait registration, match, and cancellation. In durable mode it SHALL be derivable from
durable state, never dependent on hot memory for correctness.

### EV-012 Typed acceptance outcomes
`IWorkflowEventIngress.AcceptAsync` SHALL return `WorkflowEventAcceptanceResult` with one of
`Accepted`, `Duplicate`, or `Rejected(WorkflowEventAcceptanceRejection)`. Rejection is closed to
`EventConflict`, `DirectInstanceNotFound`, `DirectInstanceTerminal`, `StartConflict`, and
`FanoutLimitExceeded`. Invalid/default arguments remain exceptions. Acceptance results expose no
provider record, wait occurrence, fiber, scope, or continuation identity. Only `Accepted` and
`Duplicate` mean OrcaCore owns the event and allow an external source to acknowledge it.

### EV-013 Runtime keyed lookup; public bulk retrieval is deferred
Correlation routing SHALL use the runtime-owned key `(DefinitionId, WorkflowEventContract, CorrelationId)`
and SHALL NOT scan application-visible instance collections. This is an internal routing/index
requirement, not a public instance-enumeration or bulk-query promise. Public list/filter/count,
multi-ID retrieval, and bulk management remain deferred with no v1 member or placeholder.

## 5.3 Matching (how events match waits within an instance)

### EV-020 Matching rule
Within an instance, a route-eligible event matches an ordinary `Active` wait if and only if the contract name, contract
version, and `CorrelationId` all match. Contract equality follows EV-003 and `CorrelationId`
uses its own exact value equality.
Additional dimensions (payload predicates) MAY be added later without breaking this rule.

### EV-021 Wait records
Entering a wait SHALL create one runtime-owned record with a `WaitId`, registration timestamp,
applicable branch identity, optional deadline and `WaitStatus`
(`Active`/`Matched`/`Cancelled`). Durable residency is not authored or recorded as workflow
meaning. An ordinary wait stores one `WorkflowEventContract` and its required `CorrelationId`.
A subscription wait stores its declaration, complete member contracts and optional resolved
correlation filter under MG-080. Both kinds SHALL be inspectable while active.

### EV-022 Payload delivery on resume
When a wait matches, the matched envelope SHALL be available to the next executing step
through the step context (`ResumedEvent`-style accessor). It is set only for the first step
after resume; subsequent steps in the same run see no resumed event. Resume without payload
access is non-conforming.

For ephemeral execution, the retained envelope includes nullable original causation,
awaited descriptor/version, event/correlation identity, original UTC occurrence and
fixed-codec payload until first admitted consumption. An exact repeated internal
per-target event remains duplicate; a changed cause reports conflict. Neither may
consume its successor.

### EV-023 Exactly-once resume
A matched wait SHALL resume its instance exactly once. Double resume from one event, or one
wait matched by two events, is non-conforming.

## 5.4 Delivery acceptance, deduplication, and event safety

### EV-030 Durable pre-wait acceptance is retained
Durable ingress SHALL persist an accepted event even when no matching wait is active. The retained
record SHALL remain claimable by a later matching wait without broker redelivery or a hot workflow
instance, and SHALL have no automatic TTL. An unresolved retained record SHALL remain observable
and progress through bounded failure handling to poison/dead-letter state rather than disappear.
Ephemeral waits are process-local and make no durable acceptance or acknowledgement promise.

### EV-031 Global identity before routing, per-target fanout ownership
The durable store SHALL bind each `EventId` to the full normalized inbound-envelope fingerprint
before evaluating route or target state. Identical redelivery returns `Duplicate`; changed content
returns `Rejected(EventConflict)`, including after target progression. Definition fanout SHALL
create stable per-target inbox ownership under the one retained membership snapshot, and each target
SHALL deduplicate and progress independently.

### EV-032 Transactional ownership and consumption (no event loss)
Acceptance SHALL atomically establish durable inbox/start-intent ownership before returning
`Accepted`. Matching and the resulting workflow transition commit atomically with inbox progression.
A crash before the transition leaves the wait `Active` and the accepted record re-matchable; a
crash after commit cannot double-apply it. External sources may acknowledge after `Accepted` or
`Duplicate`, not after the later consuming transition. Permanent inability to resolve or apply
remains observable poison.

## 5.5 Wait semantics

### EV-040 One public `Wait`
`Wait` SHALL suspend the requesting fiber with one `Active` wait record. In ephemeral mode the
record is activation-local. In durable mode the registration and complete execution position
commit before suspension; the activation is then cold-evictable and a wake-up rehydrates it as
needed. A host MAY keep the activation resident as an optimization, but residency does not
change workflow meaning and is not author-configurable. `WaitLong` is removed with no alias,
tombstone, or forced-path support.

### EV-042 Wake-up semantics are explicit
Documentation SHALL distinguish a durable wait from ingress ownership. A durable wait records a
subscription and next-eligible wake-up; durable ingress separately retains accepted pre-wait events
until a matching wait claims them. This is not a promise to replay arbitrary historical occurrences
or broker traffic. Ephemeral waits remain process-local.

### EV-043 Repeated pairs have signal-stream semantics
Each loop iteration creates a fresh `WaitId`, but `(WorkflowEventContract, CorrelationId)` identifies a
signal stream rather than an iteration occurrence. After one event consumes the active wait, a
later iteration MAY register the same pair and a later-arriving event MAY satisfy it. OrcaCore
does not claim that an envelope without a wait-occurrence identity can distinguish iterations;
authors requiring occurrence-specific matching SHALL encode that occurrence in `CorrelationId`.
At no time may two active same-key exclusive registrations coexist (EV-011). Shared interests follow EV-070.

### EV-044 Wait cancellation
Wait records SHALL be cancellable by their own timeout, instance cancellation request,
workflow deadline, termination, or another owning-scope terminal transition, moving to
`Cancelled` and leaving the correlation index. V1 has no author-visible losing-branch race.
Unresolved waits at completion follow CR-032.

### EV-045 Static and dynamic wait authoring
Structural `Wait(eventContract, ...)` SHALL be the preferred authoring form when the event contract is
known while the definition is built because it permits structural validation and precise
authored-location diagnostics. Portable `StepResult.WaitForEvent(eventContract, ...)` remains available in both
engines only for an event contract or correlation selected after business-step execution. Both
forms lower to the same exactly owned wait obligation and durable cold-capable residency.

## 5.6 Timers and time-based waiting

### EV-050 Timer primitive distinct from event wait
Time-based waiting (`Delay`/`Timer`) SHALL be a first-class primitive distinct from
event-based `Wait`, composing with the same suspension model. In durable mode timers SHALL
be durable: modeled as a scheduled fact plus a wake-up command (`TimerScheduled` →
`FireTimer`) via the timer-scheduler provider port, surviving restarts and scale-down. Hidden
thread timers are non-conforming in durable mode.

In ephemeral mode timers are **transient**: in-process, activation-local, and lost on
process exit, with no durability claim. They exist because ephemeral scenarios still need
short timeout patterns (request-reply with a 30 s timeout, step timeout policies per
EV-052/MG-041); this mirrors the Orleans timer/reminder split adopted from the research —
transient timers in both modes, durable wake-ups durable-only.

`Delay` duration, structural wait timeout, `WithStepTimeout`, and `CompleteWithin` SHALL be
positive. A zero `Delay` is rejected rather than acting as author-controlled yield. Retry
`fixedDelay` is the only time value that may be zero; no timeout or duration may be negative.

### EV-050a Ephemeral continuation and internal manual-dispatch ownership
In ephemeral mode:
- Before rewinding a retryable precommit Delay continuation, the runtime SHALL
  release only that turn's speculative waits, reservations and timers. Unaffected parked siblings
  retain their exact wait identity and deadline; an old captured delay cannot fire
  a replacement early.
- A committed timeout SHALL NOT restore its old event arm or reservation after a
  later fault or cancellation. Completed step, child and merge progression SHALL
  be selected once; a later structural fault publishes the owning failure without
  replay. Generic precommit rollback remains retryable; the affected callback
  and owning work are observed as settled after they actually return.
- Cancellation of internal manual timer dispatch before delegate admission SHALL
  leave due timer claims eligible. After admission, local observer cancellation
  SHALL NOT cancel the actual body, replay a completed timer or strand another
  unprocessed claim. Instance and host cancellation retain their authority. This
  rule adds no public manual-dispatch API.

### EV-051 Timer/event races are deterministic
When an authored wait timeout or another runtime policy arms an event and timer obligation
simultaneously, exactly one winner SHALL commit and the loser SHALL be cancelled. If a
structural `Wait(..., timeout)` timer wins, the current root/branch/item fails with
`WorkflowWaitTimeoutException` and its event obligation is cancelled before progression. An
enclosing `WhenAllOutcomes` observes that branch/item failure as data. There is no timeout
callback builder. This internal race does not expose `WhenFirst` in v1.

### EV-052 Workflow and per-attempt timeouts compose with timers
`WithStepTimeout` SHALL use the timer primitive to bound one business-step attempt. Its winner
fences/discards the attempt-local state and reports `StepAttemptTimeoutException`; a remaining
retry receives a new deadline and `AttemptNumber` while retaining `StepOperationId`.
`CompleteWithin` SHALL persist one absolute deadline measured from instance start and include
admission, fixed retry delay, delays, waits, lease queueing, every `ContinueAsNew` generation,
and cleanup/quarantine decisions. Its winner commits terminal `TimedOut` with
`WorkflowDeadlineExceededException`, stops admission, signals attempt tokens, cancels
runtime-owned obligations, and suppresses joins/merges. Neither timeout waits forever for a
token-ignoring body or proves protected external work stopped (MG-064).

## 5.7 Durable workflow-authored publication

### EV-060 Publish uses the transactional outbox
Durable sequential authoring SHALL expose `Publish` only at the approved durable placements. The
author supplies the event contract/payload and optional selectors; runtime owns event, causation,
correlation, origin, and time identities. The fixed-codec payload and schema identity SHALL commit
atomically with workflow state as a `workflow-event` outbox record.

`IWorkflowEventDispatcher.DispatchAsync(WorkflowOutboundEvent, CancellationToken)` SHALL receive
only public workflow events and return the closed success/retryable/permanent result union. Internal
continuations and provider `OutboxWrite` records SHALL never cross that boundary. Retry SHALL reuse
the committed event identity, cancellation SHALL release the claim, and permanent failure SHALL
record stable poison code/detail.

### Durable DAG implementation status

The [ready pump](../../src/OrcaCore.Durable.Hosting/Dag/DurableDagReadyPump.cs) handles run notices
and the [child pump](../../src/OrcaCore.Durable.Hosting/Dag/DurableDagChildPump.cs) handles child work.
See [qualification scope](12-acceptance-criteria.md#durable-dag-implementation-status).

<details>
<summary>Historical approval record — implementation status at the time of review</summary>

<!-- dag-run-contract-proposal:start -->
#### Durable DAG run contract: reviewed source slices checkpointed (2026-11-15)

EV-060: public workflow-event dispatch stays unchanged. Four reserved DAG kinds belong to internal runtime pumps, never public event delivery or application transports.

Full exact independently approved contract: [Task 1.1 RC-3](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-3-remediation-2026-10-05.md), with its exact API catalog. Earlier contract links below are rejected history. Approved RC-3 checkpoint e6802a3 / evidence 578593e. The four-block canonical transition is independently approved and checkpointed at 1770b2b, evidence 18bf865, activation 89e3b18. Final qualification remains incomplete.

Rejected RC-1 predecessor (resolved lease parts retained by RC-3): Dag.Hosting owns admission/mapping coordination; Durable.Hosting owns bridge-only lease access and role-free committed child-join/cancel coordination. Provider FIFO grants one bounded mutation turn (5s lease, 15s absolute cap), then release before idle/child/capacity waits. New arrivals cannot starve prior joins/cancellation. Expired boot-host observer hints have bounded cleanup; compact changed-node events retain one current full checkpoint, not a full snapshot per event. The earlier linked contract is the rejected predecessor; the superseded rejected contract/API catalog was [RC-1 remediation](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-1-remediation-2026-10-04.md). No source, canonical sync or new friend is claimed.

Rejected RC-2 refinement (2026-10-05; superseded by RC-3 below): read/decode/evaluate/normalize immutable inputs outside all lease turns; retain one physical evaluation per node/host and completed receipts across unrelated version conflicts/capacity deferral. Short commit turns only recheck and append. No mapper time budget or expiry failure exists. Exact operational pressure/gauges, provider production/test clocks, same-host FIFO outcomes, explicit captured host-limit parameter, reachable DAG-role cancellation and StartAuthorized-only persisted state were in the rejected RC-2 successor. DG-P19–21 require real-storage evidence before source approval.
RC-3 approved contract (2026-10-05): MaxConcurrentNodes remains ONLY the PER-RUN child/start-intent ceiling, never a host-global mapper pool. The distinct internal DagEvaluationParallelismPerRun=1 uses dedicated isolated run lanes and fair round-robin dispatch; a stuck mapper retains its own lane, not another run's permit. Evaluate only the lowest Ready ordinal in the free child window, zero look-ahead, one evaluation OR receipt/run/host; successful admission rechecks authored order under the fence, never mapper-completion order. Cross-host evaluation duplicates are allowed one/run/boot host. A newly Ready lower node invalidates a higher speculative receipt to avoid single-host order deadlock; capacity/time/unrelated versions do not. Non-success joins transitively block descendants. Ready hints ack bounded local wake acceptance before mapping and continuous wrapping discovery recovers acked/lost/poisoned hints. DG-P22–24 retain their full real-storage ordering, isolation and wake/death criteria; the checked-in evidence is scoped to the assertions it runs. Docs 08 CP-025/027, doc 12 AC-609/611/617 and doc 17's distinct-limit taxonomy keep their existing obligations. No mapper exactly-once promise, new option or friend is introduced. The four reviewed blocks are canonical at 1770b2b.

Transition addendum: [1.3/1.4 P3 dispositions](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-3-1-4-rc-3-transition-addendum-2026-10-05.md). Mapping may be evaluated once per run/boot host on competing hosts and after the named precommit invalidation; no exactly-once mapper invocation is promised.


Checkpointed internal slices: typed identity and provider persistence (c93411e, f62b0aaf), pumps (2fd7a7d), bridge/scheduler (e955f3a) and scheduler/schema follow-up (3f6d11bf). The registry remains ApprovedPending: full certification and public Task 8.6 are not complete. See the [Task 2.4/3.1 evidence inventory](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-2-4-3-1-source-evidence-closeout-2026-11-15.md).
<!-- dag-run-contract-proposal:end -->

</details>

## Ephemeral host drain and producer sealing

For MG-066/067, Closed SHALL leave accepted-instance event matching, new output
waits, delays, timers, retries and resource continuations operational. An already-
initialized pending start can complete normally during Closed. From Stopping, no
new live ingress/wait or business attempt is admitted; entered callbacks, dispatcher
turns, timer disposal, first cancellation dispatch and required fences/notifications
remain owned and joined. Successor ownership precedes predecessor release. After
Completed, late sealed trampolines only check the gate and return, without user/DI
access, rearming or commits. This changes no durable acceptance/reminder guarantee.
The timing and handoff tests are AC-547/548/550/552, not wall-clock sleeps.

## Owner handoff for EV-032, EV-050, EV-050a, EV-051 and EV-052

Acceptance, timer claims and notifications SHALL convey no execution authority. Only the
owner consumes the exact obligation, checking deadline, generation, wait and route revision
under serialization. Preserve distinct deliveries, match/timeout exclusion and the original
workflow wake through rollover. Coalesce only redundant readiness hints. Early callbacks
rearm the exact wake. Hold settlement through restoration and successor admission.
Transfer a still-needed workflow deadline to tracked control-only shutdown work before
sealing ephemeral producers. Durable suspension, runnable commits and pending dispositions
must leave a recoverable obligation independent of a busy observation or missed notification.

### EV-070 Subscription declaration and lifetime

In both engines a named typed subscription SHALL declare one nonempty, closed set of concrete event contracts assignable to its family type. Limit each concrete name/version to one shared declaration per workflow. Each declaration has an optional exact correlation filter. Freeze the expanded list in the manifest. A future type or version cannot change existing membership. Evaluate selectors once per successful initialization from detached state. Publish the resolved set atomically with successful Init, preserving DR-081. A failed initialization exposes no membership. Preserve interest through successive waits, recovery and ContinueAsNew until terminal election. No implicit interrupt or execution on arrival.

EV-011 and EV-043 exclusive uniqueness SHALL remain in force for ordinary waits only. Shared registrations create no exclusive index entries. Multiple instances can park for the same event and filter. Inside an instance reject overlapping active consumers of the same concrete contract and correlation before parking, including an unfiltered family. Distinct reply and shared delivery lanes cannot consume each other's copies. One explicit shared wait creates one fresh occurrence with the complete declared member set, filter and optional timeout. Select the oldest eligible target delivery across all members and correlations after filtering routes. Include empty observations in subscription revision checks. Apply EV-022/023 and EV-044/051 to the winning occurrence. Losing cancellation or timeout cannot erase an independently accepted signal.

### EV-071 Durable routing and receipt identity

The Subscriptions route SHALL atomically snapshot all active matching declarations in one application store. A non-null ReplyDefinitionId additionally reserves one ordinary correlation reply for that definition, excluding all its versions from shared membership even before the payee exists. The reply can be claimed later under EV-030. Shared-only empty membership is valid. Each other definition may have many recipients. Redelivery uses the first committed membership. Never route a second envelope with the same EventId to obtain observer copies.

Direct, Correlation and StartOrDeliver retain exclusive eligibility. DefinitionFanout retains all current nonterminal instances across versions. Assign each target copy to its matching shared declaration if present, otherwise to ordinary delivery. For a pre-Init target, retain the copy unassigned until successful activation or terminal disposition. A Subscriptions event accepted before activation excludes this target. Preserve early exclusive replies in either order.

Resolve accepted EventId first, including on every route-state rejection race. Compare complete normalized envelope including the concrete wire schema proof, pending input schema where applicable, and optional reply definition. Same ID with changed content conflicts. An identical retry stays Duplicate. Cap one acceptance at 1024 targets including a possible reply. Excess returns FanoutLimitExceeded. At 1024 pending shared copies per target, reject new capacity demand exceptionally before ownership with InvalidOperationException. Count unassigned fanout reservations against that bound until resolved. This transient admission failure permits a new snapshot on retry. A full observer can therefore delay a combined reply. Use Correlation alone for independently available replies. An already accepted obligation never expires by age. One event permits at most one committed consumption per instance. Disable membership at terminal election and drain unresolved deliveries to observable terminal disposition with bounded recoverable cleanup.

### EV-072 Ephemeral shared delivery

Use the internal local route and current process only. Atomically reserve the frozen targets, pins and target capacity and publish the event fingerprint, receipt and pending references under the routing gate before releasing it. Do not hold that gate across author execution or owner waits. An exclusive local reply requires a matching live wait. A combined request without that wait returns NoActiveWait without inserting any copies. Owner turns serialize per-target identity, classification and consumption. Limit fanout and pending copies as in EV-071. Cancellation before acceptance releases reservations. After acceptance it stops only the caller, preserving host-owned completion or terminal disposition. Duplicate/changed-cause decisions precede recapture. Retire pins after each disposition. Bound host receipts as specified in document 17. No broker acknowledgement, new public Ephemeral ingress or cross-process progress is implied.

### EV-073 Independent delivery failures

EV-030 and EV-032 poison applies to proven permanent failures and exhausted bounded delivery attempts before consumption. Each affected Durable delivery generation SHALL stop automatic processing with one open dead letter. A proven terminal target before consumption has an observable Undeliverable disposition eligible only for closure. Preserve the original acceptance and every unrelated obligation. Failed workflow execution after a committed match SHALL NOT create a new delivery. A rejected envelope creates no accepted work. Preserve Duplicate and EventConflict before routing, including after administrative actions.

Unmatched waits, a missing local capability, ownership contention and elapsed age SHALL NOT consume failure budgets or retire accepted work. Report these separately. Broker acknowledgement after Accepted or Duplicate is independent of later recipient outcomes. Ephemeral isolates failed local copies and reports bounded local diagnostics under EV-072. It provides no persistent dead letters, repair commands or broker acknowledgement.
