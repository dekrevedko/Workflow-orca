## Context

This proposal targets [PR #74 at 4224315b](https://github.com/dekrevedko/Workflow-orca/commit/4224315b418024253e157b9f6c83c9b3030cf331). The original [issue map](../../../docs/releases/1.0.0-rc.2/claims/architecture-review.md) motivates regression schedules. Those reports describe older versions. Their fixes and the earlier 138 local passes do not certify this change.

The branch already serializes commands through `InstanceLane`, uses `InstanceExecutionLane` in ephemeral execution and keeps local step admission through result commit. PostgreSQL adds a private advisory-lock session and observes cancellation through `PostgreSqlStepActivity`. The driver, continuation pump, timer dispatch, management and resource recovery still make separate decisions about when to advance. A check in memory cannot reject a previously sent write after another worker takes over.

Three changes after 7fb8bf67 matter here. First runtime lookup installs staged definitions for DAG admission and cold recovery. Timer dispatch tracks the handoff while restoring one-shot wakes. PostgreSQL protected-step tests now expect cancellation to remain requested while the live step holds activity, then check a late external submission separately. Preserve these behaviors. The existing equal-stream-version outcome fixtures also allow either append to win after session loss. New fixtures must distinguish which write serialized before takeover.

## Goals / Non-Goals

**Goals**

- At most one current execution owner per workflow instance. Let unrelated instances run concurrently and let cold workflows have no resident owner.
- Preserve shared plan semantics, caller-visible acceptance and detached state while making control decisions responsive during blocked author code.
- Reject stale writes across hosts and preserve the exact attempt, wake, resource and effect obligations at every recovery cut.

**Non-goals**

- No Orleans dependency, dedicated thread per instance, public owner handles or permanent cluster directory. This borrows non-reentrant turns from Orleans. The [optional Orleans host](../../../docs/orleans-engine/README.md) remains separate.
- No cross-host ephemeral failover, cross-stream transaction between a DAG and its children, preemptive termination of application code, or exactly-once external side effects.

## Decisions

### 1. One owner of decisions, separate physical work

```text
 Start / ingress / timer / retry / recovery         cancel / terminate
                 |                                        |
       accept or retain signal                     record control intent
                 +-------------------+--------------------+
                                     v
                      per-instance single reader
                        |                    ^
              supervised dispatch     result / return
                        v                    |
                 detached application invocation
```

A turn runs a bounded segment of the plan. Each command still has its own atomic commit. Only the owner selects the fiber, authorizes an invocation, elects an outcome or advances the committed position. A turn can end after dispatch with the owner still active. During an unfenced invocation the owner admits control, bookkeeping and settlement only. Another fiber cannot enter author code. A blocked structural wait releases its path token and permits cooperative siblings to run. A parked ForEach item retains its node-local slot. A DAG run keeps its existing FIFO arbitration and short turns. Each child has a separate workflow owner. Never hold a run turn waiting for a child owner.

| State | Allowed action | Exit |
|---|---|---|
| Cold or idle | Record work and schedule one eligible activation | Local admission or conditional durable grant |
| Ready | Recheck controls, clocks, definition, position and capacity | Commit structural work, block, yield or authorize a body |
| In flight | Signal, fence, record obligations, accept a matching result | Settle outcome once or enter stop processing |
| Stopping | Reconcile returns, deadlines, queue and ticket disposition | Publish the winning terminal fact with its checkpoint and notices |
| Terminal | Read immutable outcome and finish residual physical accounting or trusted cleanup | No resumption |

These are internal scheduling states. Public status continues to derive from the committed workflow. A fenced body can outlive a state change. Track such bodies separately until actual return. Late callbacks can discharge their own physical obligations only.

Use a shared decision module in Core and mode-specific adapters. Integrate the existing lanes at their entry points. Avoid awaiting a nested command on one's own mailbox. The durable driver and ephemeral adapter submit results to the same decision rules. The owner never awaits a business body, user cancellation callback or external signal on the reader. Run synchronous prefixes and potentially blocking authored selectors and merges on supervised detached work with bounded admission. Preserve pre-acceptance Init and typed registration errors. A callback result is usable only at its captured instruction and dispatch. Keep control and completion scheduling independent of occupied body slots. Fair turns bound work per instance without introducing an independent host-wide advancement ceiling.

A single mutex around the driver would serialize requests but could also block cancellation behind the code being cancelled. A lock per command leaves the interval between dispatch and outcome unprotected.

### 2. Admission, wake and sleep

- Atomically resolve a start key and its payload. Join a compatible pending admission or return its committed binding. Preserve provisional-start abort, observer cancellation and existing first-response semantics. Never hold the registry lock across author code. Persist the disposition of a rejected registration before responding. A failed wait registration cannot later acquire a payment.
- Durable callbacks persist accepted envelopes and route or start intents before reply. Preserve global identity checks, shared route revisions, fanout targets and transactional inbox consumption. Accepting or claiming an event confers no execution right. Inline processing also enters through the owner. Keep definition-less ingress able to hand off. An owner checks exact catalog binding before business admission, including first runtime lookup. Missing definitions stay eligible for a compatible peer.
- Coalesce only equivalent readiness hints. Never merge distinct commands, envelopes, deadlines or completions. Reserve control and return capacity independent of ordinary mailbox saturation. Apply backpressure before acceptance or leave durable work discoverable. A ready flag plus an atomic check of pending arrivals during detach prevents a wake from being lost. A late callback addresses the captured incarnation. A live successor receives a new signal for unresolved work.
- In ephemeral execution retain local instance state across idle lane eviction. Account for the entire timer handoff, including restoration and successor admission, before reporting settlement. Retention and host shutdown include speculative callbacks, bodies and pending commits. Process loss ends the instance.
- Durable commits that leave runnable work create a successor wake atomically. Cold wait commits include the registration and due wake. A durable in-flight marker remains discoverable for takeover. A pending disposition retains a reconciliation wake. Drop the local owner only after one of those dispositions or a terminal commit. A busy signal alone never acknowledges the last recovery path. Use bounded batches and isolate each group's error and cancellation. Do not let one blocked workflow monopolize timer dispatch.

### 3. Execution authority across hosts

Pick per-instance renewable grants over static partition leaders. Hot keys remain serialized, while unrelated instances can migrate independently. Existing stop, control and attempt events remain distinct from grant bookkeeping.

| Identity | Purpose and lifetime |
|---|---|
| Store incarnation, workflow stream InstanceId | One authority record across all hosts, partitions and generations |
| Worker boot ID, ownership epoch | Fresh process incarnation and monotonically increasing grant number, including reacquisition by the same worker |
| Stream version, generation, instruction occurrence | Expected committed position and exact binding for a decision |
| StepOperationId, AttemptNumber | Logical visit and policy ordinal, stable on uncertain redispatch |
| Physical dispatch ID | One invocation and its separate return record |
| Claim attempt | Exactly one timer, outbox or continuation claim |
| LeaseProtectionToken, occurrence and ticket generations | Business resource authority, never interchangeable with an execution grant |

Create the authority record under a unique constraint at the first durable binding. Bind the governance partition immutably there. A host with incompatible partition settings must reject the binding before acquiring a grant or scheduling work. Configuration, definition version, generation and tenant routing cannot subdivide an existing stream.

**Lifecycle.** The store serializes acquisition, renewal, control registration, release, takeover and mutation on the same authority record. Use provider time sampled under exclusion after waiting for locks. A grant is valid on the half-open interval before its expiry. Takeover of an expired or released grant increments its epoch even with no stream change. No epoch reuse, including eviction or ContinueAsNew. Retain a high-water mark or irrevocably retire the key. Fail closed on exhaustion. Provider clock changes cannot resurrect a retired epoch. After restore isolate former writers and establish a fresh store incarnation before admitting work.

Renew per active owner independently of user code, only while its reader acknowledges control and remains responsive. Renewal compares boot, epoch, revision and unexpired deadline. No revival after expiry. A worker unsure of renewal stops new dispatch, signals outstanding attempts and reconciles durable evidence. A lost release reply requires reading the exact receipt or current grant. An old release cannot clear a successor. Hold no transaction over author code. A cold wait with no runnable sibling or residual duty returns the grant. Use an indexed expiry scan plus durable wakes to reclaim abandoned in-flight work independently of the ordinary pump claim interval.

**Linearization.** For a write, lock the authority and affected records in a declared common order, recheck time, grant, control revision, expected stream version, plan, generation, position and relevant attempt or obligation before the first conditional write. Check the worker's clock-independent grant identity even if the stream version is unchanged. Serialize the entire transaction with takeover. A successful check and conditional write under exclusion orders the decision before any takeover waiting on that transaction. A rolled-back transaction wins nothing. A delayed packet checked after takeover fails. A preflight query, cached lease or lock on another session is insufficient. Use a provider time floor per authority key to prevent backwards time from undoing an observed expiry. Persist the observed time floor or retire the epoch even on an expiry rejection. If a later write would roll this observation back, separate the rejection from the failed mutation and commit the fence before reporting expiry. A failed transaction with no committed observation requires a fresh check. Clock stalls can delay progress. The epoch check preserves safety.

Declare a lock order for each transaction family before source work. Order shared route, binding and fanout keys canonically, then per-instance authority keys in sorted order, workflow records, governance partition and claim receipts. Transactions needing an earlier key discovered late release and retry from a fresh observation. For release, renewal, resize, promotion and trusted management, discover affected keys without holding mutation locks, take the full ordered set, then revalidate the partition revision, membership, ticket identities and complete affected FIFO prefix. Restart on drift. Replace the current governance-first paths in PostgreSqlResourceGovernanceStore and SqlServerResourceGovernanceStore / SqlServerStateDocumentStore. Never request an earlier lock while retaining the governance lock. A paused transaction can block takeover until database cancellation, rollback or commit. Bound transaction and lock timeouts and test a disconnected client holding locks. Keep independent DAG operations separate. Use bounded transactions and retry transient conflicts without running a new body. A stale epoch exits the driver. An ordinary version conflict reloads and revalidates the prepared result. Never replay solely to resolve an append conflict.

**Storage adapters.** PostgreSQL is the first production adapter. Move authority enforcement into the mutation transactions. Remove reliance on the old independent session as the deciding vote once stale-session tests pass. Keep activity notification and lost-signal polling. SQL Server must enforce the same rules in transactions covering its shared state documents, with real restart and competing-writer evidence. InMemory serializes within one shared development store only. Ephemeral uses one local reader and a non-reused activation identity. Never claim distributed exclusion between separate local registries.

**Claim compatibility.** Keep claim identity separate from ownership. Use internal fenced claim ports returning a unique attempt handle, including for two successive claims by the same process. Make legacy advanced operations that lack the handle, including ITimerScheduler claim and TimerId-only CompleteAsync and ReleaseAsync, fail explicitly without mutation on this schema. Never infer the handle by looking up the latest claim. Verify all public registrations, including maintenance paths. Document the behavioral break and reject incompatible workers before cutover.

### 4. Management from any host

A remote caller can persist an idempotent control intent and signal the owner without running an interpreter. The write serializes against owner decisions, increments the control revision, records store order and creates a recovery wake. It does not itself publish workflow status. Every dispatch and result commit checks the control revision and outstanding intents. The current owner must service them before further ordinary progression. A notification is an optimization. Recovery scans and bounded polling cover missed notifications. A control-only priority takeover may atomically revoke the current epoch and grant a new one for stop processing when the owner cannot respond. It cannot run business code. Retain the old physical activity record and signal its original worker even after revocation. A forced termination may use this path at the next commit boundary. Never create an independent management lane.

| Race | Proposed rule |
|---|---|
| Terminal already committed | Return the existing terminal disposition. No reopening. |
| Cancellation versus body result | Intent recorded first blocks the result. A committed result stands. Apply the request at the resulting position if still live. |
| Graceful request during a live body | Commit CancellationRequested, signal it and close admission. Return Requested only after that commit. Duplicate requests observe AlreadyRequested or AlreadyTerminal. |
| Termination during graceful cancellation | A still-pending graceful request can be escalated. Fence at the next atomic boundary, skip retries and joins and resolve obligations before returning Terminated. |
| Expiry versus successful result | Compare absolute time at the serialized election. Equality is expired. Workflow timeout wins over step timeout. |
| Step timeout versus graceful request | If no final decision exists, an accepted stop suppresses any unelected step timeout, including an overdue one. An already committed retry is cancelled before admission. An earlier elected final failure stands. |
| Workflow expiry during graceful cancellation | If no final disposition has been elected, elect TimedOut. A pending cooperative request cannot disable CompleteWithin. |
| Multiple final decisions during delayed cleanup | Preserve the first durably elected final decision. A due workflow deadline at election precedes a newly presented stop or result. Persist a pending decision with its cleanup before publishing. Concurrent callers recheck after resolution. |

At each decision, honor an existing final election first, then a due workflow deadline, then termination, then graceful cancellation, then ordinary step timeout and finally an eligible result. Serialize registration against election. An unelected step timeout cannot supersede an accepted cancellation even after takeover. If a step timeout already fenced the dispatch and scheduled a retry, the residual body is physical work only. Cancel the retry and settle the stop without making that residual the current step. Preserve the workflow deadline and its wake until final election. Amend CR-030 and the Core transition table to support `CancellationRequested` to `TimedOut` where represented explicitly. Preserve the same observable order in modes projecting a pending flag.

**Graceful activity after takeover.** Track the current dispatch separately from grant and session lifetime.

| Observation | Graceful action without a higher priority decision |
|---|---|
| Active in the local process, or current remote dispatch with a valid activity heartbeat | Keep `CancellationRequested` and signal the worker. A live rollback may stay pending even beyond the step deadline. |
| Exact return recorded, or independently proven process death | Settle the cancellation after the required disposition. Return or death does not settle an external submission. |
| Revoked dispatch with no return and an expired activity window | Record loss of contact, permanently fence that dispatch and allow logical cancellation after disposition, even without a workflow deadline. Mark physical stop unknown. Quarantine uncertain protected work. |

Create the durable activity window at authorization. The supervising runtime may renew that exact record independently of execution ownership while it observes the body still active, acknowledges control and relays cancellation. Use serialized provider time and a bounded expiry with no revival. On loss of contact, require revocation or takeover as well as activity expiry before the unknown path. Retain a due wake for each pending observation. Activity grants no right to dispatch, settle an outcome or release a resource. A paused worker can resume after logical cancellation. Its local slot remains occupied until actual return. In ephemeral mode use direct local knowledge, with no inference of death by elapsed time.

**Return evidence.** A trusted supervisor can append a return receipt against its recorded store, instance, worker boot, epoch, generation, operation, attempt and physical dispatch after revocation or terminal publication. Authenticate the reporting supervisor and condition the write on the original dispatch identity. Serialize with disposition. Coalesce an identical retry after a lost response, reject substitutions and persist a wake for a pending decision. The current owner rereads this evidence or polls after missed signals. A receipt records physical return only. It cannot apply a result, change workflow state, renew ownership, discharge an external effect or release any ticket.

Never wait for an invocation to elect a deadline or forced stop. A caller cancelling an observation stops only the observation. A query's independent timeout, a sibling worker error and host drain are separate from workflow cancellation.

### 5. Attempt and time accounting

Use one authoritative clock per decision domain. Provider time decides durable deadlines, grant expiry and retry eligibility. Use the existing injectable clock seam in tests and TimeProvider for local scheduling. A local notification only prompts a check. Rearm early wakes and split long platform waits. Recheck the workflow deadline before structural work, admission, commit, merge and rollover. Preserve its original value and wake through ContinueAsNew. Wait match and wait timeout compete on the same obligation and commit one winner. Neither grants a policy retry to a structural wait.

On a retryable failure commit the next ordinal and eligibility instant. Pending backoff and capacity wait have no fresh step deadline. When ready, reserve the throttle, revalidate all gates and commit the new in-flight coordinate with its absolute attempt deadline before invocation. Once authorized, queue delay, pauses and crash recovery consume that budget. A step body receives the last committed detached state. Persist a new physical dispatch identity on any authorized redispatch. Late results from earlier dispatches cannot win even when the ordinal is unchanged. No clock reset on recovery.

When a step timeout wins under section 4, revoke the result, signal the attempt, discard the speculative copy and decide retry or failure without acquiring another body slot. Retain actual throttle and transient-pool occupancy through physical return. Unprotected, fenced work can overlap a later attempt if capacity permits. A protected retry retains its exact occurrence, tickets and token under AmbiguousHeld and waits for evidence excluding prior live body overlap. Success alone does not settle earlier ambiguity.

### 6. Resource and effect safety

Use the existing provider governance aggregate as the sole authority for ticket allocation. Execution lease expiry never returns resource units. For a queued withdrawal or definite release spanning workflow and governance records, first persist the exact intent with the workflow position and decision. Block conflicting progression. Execute it conditionally under the current grant and exact ticket generations or queue identity. Persist an idempotent receipt. On recovery, adopt the immutable intent under a fresh grant, verify the receipt and finish only the matching transition. Recheck a grant that beat cancellation. Release a proven unentered acquisition or quarantine ambiguity. Never lose a queue entry between inspection and cancellation.

**Cold FIFO promotion.** A release or trusted resize can reserve tickets for a queued workflow with no live execution grant. Only the governance aggregate may do this, as a reservation with a recoverable wake in one transaction, never as workflow advancement. Under the ordered locks in section 3 revalidate every affected queue occurrence, checkpoint, control revision and pending intent, existing disposition, workflow deadline and multi-pool membership. Stop-first or deadline-first blocks reservation and wakes the owner for withdrawal. Do not skip a blocked FIFO head. Reservation-first makes the exact ticket group discoverable for settlement. Only a current workflow owner can activate the reservation after checking the same gates again. If a stop intervened, release a proven unentered group or quarantine uncertainty.

Ambiguous exit transfers the exact occurrence to capacity-reserving quarantine before returning a branch, merging, notifying a parent or publishing terminal status. Require trusted stop confirmation or a resource-enforced fence for later release. Advanced reconciliation authenticates the exact occurrence independently and cannot execute the workflow. A terminal fact, completed callback, review mark, expired owner or elapsed time cannot substitute for external stop proof.

A worker paused after authorization can still physically call an external system after losing its grant. Every stale workflow write fails. External effects remain at-least-once. Deduplicate by StepOperationId and application receipt. If protected dispatch is uncertain, allow redispatch only after trustworthy evidence that the old process or exact invocation stopped, or a resource fence that makes stale protected action impossible. Otherwise retain the obligation, report the condition and reconcile without an unsafe retry. An external fence must support the intended successor under the retained token or redispatch stays blocked.

### 7. Failure cuts and handoff

| Last known fact | Recovery |
|---|---|
| Start or event accepted, wake lost | Resolve the same binding or inbox identity. Activate an eligible host from durable work. |
| In-flight marker, no outcome | Load a consistent checkpoint and tail. Check controls and deadlines first. Reuse the same operation, ordinal and deadline on permitted redispatch. |
| Effect sent, outcome unknown | Reconcile by operation identity. Preserve protected uncertainty. Never infer submission failure from an absent workflow commit. |
| Append in transit during takeover | Inspect committed evidence by exact decision identity. A stale transaction cannot win after the epoch changes. |
| Committed result, lost acknowledgement | Complete disposition from the journal, never re-enter that completed operation. |
| Cleanup intent or receipt, no terminal | Resume exact cleanup and publish once. A held receipt from an older epoch is evidence only for the same intent. |
| Graceful durable drain | Stop claiming, finish safe commits, persist unresolved work, conditionally release each unfinished claim and relinquish the grant. Preserve uncertain physical work and customer intent. |
| Ephemeral shutdown | Follow Closed and Stopping admission rules. Transfer still-needed deadlines to the shutdown owner before sealing ordinary producers. Join bodies and callbacks. Incomplete retains ownership. Completed requires quiescence. |

During ephemeral Stopping, a tracked shutdown task waits on the original absolute deadline or a state change and submits control-only turns through the same owner. It takes its settlement pin before ordinary timers relinquish theirs. It cannot admit business work or rearm a sealed producer. A waiter admitted earlier can observe TimedOut while a blocked body still makes StopAsync return Incomplete. Join this task and every remaining pin before Completed.

## Risks / Trade-offs

- **Renewal and contention cost.** Batch renewal without coupling failures. Measure active grants, renewals, lock waits, wake latency, unrelated-key progress, failover delay and throughput against the pinned baseline.
- **Availability under uncertainty.** A partition can force safe loss of progress. Keep durable control delivery, observable pending work and explicit reconciliation. No finite completion promise under unbounded outages or unsafe protected replay.
- **Schedule changes.** A stronger fence changes some allowed winners in D06 and worker recovery fixtures. Retain the old evidence, add discriminating schedules and review any changed assertion. In ProtectedStepLeaseRecoveryTests and its Worker fixture, split body return from the delayed submission on SQL Server as well as PostgreSQL. Requiring Cancelled before letting a still-active SQL Server body return creates a cycle. Keep a separate live-rollback schedule. Replace synthetic advisory-lock-only evidence in RemoteCancellationTests and ActivitySessionRecoveryTests with actual monitored dispatches when retiring that lock. Keep host eligibility and deterministic business outcomes separate.
- **More persistent metadata.** Bound active work and index discovery. Retain identity and receipts as long as stale input remains possible. Never reuse an epoch on compaction or cold activation.

## Migration Plan

1. Review the proposed deltas and the contract map in tasks. Amend canonical requirements and verification inventories before implementation. Record approval for the exact affected slices.
2. Introduce shared local decisions and differential tests. Add conditional durable operations and certification behind the same internal interface. Never expose an unfenced mixed mode to production.
3. Require fresh first-create schemas and version checks before admitting writers. Drain the old deployment, reconcile unresolved work and keep the old store and exact binaries isolated. Refuse incompatible startup, including callback and maintenance writers.
4. Qualify one cohort and restore on an isolated fresh incarnation. Roll back only before new admissions or after draining and reconciling the new cohort. Never point an old writer at new state or resume both copies of a restored workflow.

## Open Questions

The safety rules above are proposed decisions. Before source approval, choose and record grant duration, renewal margin, missed-signal polling bound, control takeover bound and per-turn budgets using measured failure and load schedules. Decide which existing trusted operations can supply cross-process stop evidence for protected redispatch. Without adequate evidence the conservative rule is to keep the work blocked and capacity reserved. No additional public management capability is assumed.
