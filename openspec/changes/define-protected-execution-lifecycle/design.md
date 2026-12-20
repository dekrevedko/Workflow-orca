# Protected execution lifecycle

**Approved contract with [adoption record](artifacts/sync-openspec-provenance-2026-12-20.md)**

## Context

A warehouse reserves one press and one crane. A routing condition throws before the first operation. An observer should learn that the job failed only after both units have been returned. A different job submits work to a machine and loses the reply. Until a trusted source can exclude further action, both units remain reserved even if the workflow has completed. The difference is what happened to the work. The identity of the worker handling the next instruction should have no bearing on that decision.

The [proposed numbered amendments](artifacts/requirements-audit.md#proposed-numbered-amendments) specify the normative text for review. The [requirements audit](artifacts/requirements-audit.md) separates current contracts, historical rationale and implementation gaps. The [evidence and verification plan](artifacts/verification.md) distinguishes reproduced behavior from risks. OpenSpec deltas cover [runtime](specs/durable-runtime/spec.md), [persistence](specs/durable-persistence-and-outbox/spec.md) and [verification](specs/quality-and-verification/spec.md).

## Goals / Non-Goals

Keep the existing workflow owner, cooperative fibers, physical dispatch records, resource-governance aggregate and DAG bridge. Define one rule for all exits from an acquired occurrence. Preserve ordinary bounded parallelism, cancellation responsiveness and progress across clean handoffs. Fail safely when external work remains uncertain.

This change introduces no thread per branch, new actor system, nested fan-out, new public builder, background supervision platform, lease TTL, cross-stream transaction or exactly-once external guarantee. Ephemeral execution has no durable lease to settle. Shared reducers must retain existing ephemeral behavior.

## Decisions

### 1. Keep four independent facts

| Question | Authority | What the fact cannot establish |
|---|---|---|
| Who may advance the workflow? | Current provider-fenced execution grant and control revision | Whether a previous body or an external job stopped |
| Was a physical invocation possible, and did it return? | Exact durable dispatch, non-entry proof or return observation | Whether an external submission took effect or is still active |
| Is the protected effect resolved? | Recorded causal evidence for this occurrence, including any earlier ambiguity | Ownership of a new grant or permission to mutate unrelated tickets |
| May this outcome become visible? | Matching full release receipt or committed quarantine transfer for every required obligation | Permission to reuse quarantined units |

Use the existing lexical lease identity across all instructions. Bind the store incarnation, governance partition, instance, generation, fiber, scope entry, obligation, holder, protection token and original normalized request. Once reserved, retain the entire immutable grant including ticket IDs, pool, units and provider generation. Attach logical operation, policy ordinal, physical dispatch and applicable deadline only when they exist. A predicate has authored provenance and an occurrence, never a synthetic physical invocation. Only a valid terminal observation for a previously accepted job can close that outstanding job. A later operation cannot erase earlier ambiguity.

### 2. Recover from committed facts

| Evidence at takeover | Required behavior |
|---|---|
| Committed retry due later or waiting for capacity | Keep its wake, ordinal and eligibility. Start no new attempt clock until policy admission. Inherit the prior effect classification. |
| Admitted attempt with positive proof that entry was impossible | Revalidate controls, authority and original deadline. Dispatch once under the same coordinate if still eligible. |
| Dispatch may have occurred and the prior body may run | Preserve ambiguity and capacity. Exclude overlapping protected invocation. For any retry or redispatch of that operation require exact physical return or proven death of the invoking process. A resource fence alone can establish safe capacity release under MG-064 but cannot establish physical non-overlap. |
| Exact return exists, result commit unknown | Reconcile the committed winner and tail first. Return can resolve physical overlap while the external effect remains uncertain. |
| Prior outcome already committed | Resume the committed next action. Never repeat a body to repair acknowledgement loss, a version conflict or cleanup. |

Every policy retry needs an elected retry and a recorded effect assessment. Only an occurrence with no remaining external work and no elected ambiguity can reach ordinary release. An authorized retry can carry unresolved effects forward. A mere lack of a dispatch record is insufficient. Positive non-entry requires a protocol that durably separates eligibility from possible entry and fences the earlier writer. Treat historical in-flight markers conservatively. Only the current authority may commit the next decision. A late return belongs to its original dispatch and changes no grant.

Preserve local admission witnesses for same-process contention and delayed acknowledgements. They may postpone local entry. They cannot determine durable certainty. Store the prior disposition with the fenced decision that installs a new eligible attempt, before retiring the old dispatch as current. Reuse existing fields wherever their interpretation is unambiguous.

### 3. Decision A — record what an integration can prove

Bind an evidence policy to the registered definition version and protected step path. A policy either uses engine evidence alone or names one trusted integration and protocol version. Pin the policy digest and whether success completes the protected work or can leave an external job running. A path with an external lifetime requires a trusted source and terminal validation. Do not infer this from the presence of a wait. Reject conflicting reuse of the same definition version. Select eligible workers before claiming business work. A missing required adapter defers business work and preserves controls. A callback, sweeper or message cannot provide evidence by claiming to be that adapter.

Use a narrow provider-neutral operation at the trusted Durable hosting boundary. For a frozen dispatch identity and a reported disposition it returns a stable evidence identity, a verdict and a durable reference to the authoritative record. Keep raw grants, secrets and physical identifiers out of authored state. An adapter may mediate the call and retain a receipt keyed by a runtime-supplied opaque correlation before reporting the result. Queries are read-only, bounded, idempotent and outside provider locks. A claim of rollback covers all activity that could have escaped that invocation. A transaction abort cannot certify a message sent on another channel.

| Evidence | Decision |
|---|---|
| Engine excludes entry through a committed pre-dispatch position and fencing, or a pure structural decision failed before a step | No new effect. Preserve all earlier unresolved effects. |
| Successful return completing synchronous work | Resolve this dispatch only. Duplicate suppression and later success never clear earlier uncertainty. |
| Successful create-or-observe with work outstanding | Keep the accepted external lifetime and original identities through suspension. Release normally only after the required in-lease terminal validation and resolution of all other effects. |
| Trusted integration establishes rejection before any effect, or complete rollback with no independent work | Accept the exact attestation before electing a clean retry or exit. Store the evidence with that decision. |
| Unproven failure, timeout, possibly submitted work or uncertain recovered dispatch | Carry uncertainty through authorized execution. Detach into quarantine at exit. Only the existing stop or effective fence procedure can subsequently free those tickets. |

A step returning `Completed` or `WaitForEvent` may have submitted external work. Record each accepted job with its originating operation, token and external incarnation in the same commit as completion or wait registration. Preserve that record independently of step policy. Apply DR-AC-021 to the first validation on resume. A matching trusted terminal observation discharges that job alone. Unproven submission stays ambiguous. A pure wait with no external work adds no such duty. On cancellation, predicate failure, invalid report or any other exit before proof, quarantine the unresolved group.

A provider records acceptance and terminal validation as distinct observations linked to the original submission. It records each verdict against the occurrence and the exact operation, ordinal and physical dispatch when present. Repeating the same proof is idempotent. Reject substitution. A conflicting authoritative record blocks unsafe settlement for investigation. A stale owner may only report its own exact return. It cannot elect a new outcome. No business call may be repeated just to obtain proof.

Classify an unavailable result conservatively at the election. Only fully verified evidence available at that decision can avoid ambiguity. Never clear an elected ambiguity retroactively using a late rollback assertion. No live confirmation of `AmbiguousHeld` is introduced. Rejecting a database command, an exception type or `StepResult.Failed` alone supplies no guarantee. Trust in the adapter is an operational decision, like trusted stop confirmation. A false assertion can harm external systems. Restrict registration and audit provenance.

**Compatibility.** Keep the old #128 and #77 workloads as historical controls. A step that merely returns `Failed` cannot distinguish an early rejection from an external call with the same error. Run the original inputs on the predecessor and explicitly test the conservative path on the new protocol. Add equivalent instrumented integrations with real authoritative proof to require the original exact-release behavior. Do not silently relabel a quarantine as a passing normal release. #139 needs no integration when the pure predicate is the first possible instruction. A predicate after a prior ambiguous invocation inherits the uncertainty.

### 4. Settle the occurrence before exposing its outcome

The stages below describe workflow duties. They are not additional public lease phases.

```mermaid
flowchart TD
  A[Observe a protected exit] --> B[Elect and persist the intended outcome and recovery duty]
  B --> C{Prior effect resolved?}
  C -->|Yes| D[Close the exact group idempotently]
  D --> E{Matching release receipt?}
  E -->|Yes| H[Apply the consumer and control checks]
  E -->|Missing or inconsistent| F[Block publication and reconcile]
  F -->|Verified receipt| H
  F -->|Verified intact group and no conflicting receipt| D
  C -->|Uncertain| G[Commit quarantine and retain all units]
  G --> H
  G -->|Trusted confirmation or effective fence| I[Release the exact group once]
```

- **Before acquisition.** A request selector can fail with no grant. A queued cancellation withdraws demand. If reservation won before activation, compensate the exact group once. Preserve the four existing acquisition barriers.
- **Definite exit.** Persist the elected outcome, failure provenance when applicable, original grant and outstanding duty. Keep the outcome unavailable. Close the group under the provider's existing lock order and revalidate the winning decision, current authority and full affected FIFO prefix. Require an exact ordinary release receipt. A stop-confirmation receipt cannot impersonate normal release.
- **Ambiguous exit.** Retain the live obligation while the scope remains recoverable. When detaching, commit `Quarantined` before dependent progression or atomically with the dependent outcome. Retain every unit. Only trusted causal confirmation or an effective end-to-end fence can later free the group. Keep the detached obligation independent of any caller's confirmation ID. Only the atomic governance acceptance of a trusted request binds its ID and releases the original group. Reconcile a winning receipt even after terminal publication. An unresolved governance write calls for reconciliation. It cannot establish an ambiguous business effect.
- **Recovery.** If the close acknowledgement is lost, inspect the exact persisted receipt. Reissuing an idempotent close is safe only against that same intent and still-owned group. Reconciliation may find a newly admitted successor already using the units. Never infer failure from a nonzero pool count. Missing active tickets follow `LeaseLost` rules. A partial, stale or contradictory receipt preserves the duty and original evidence for repair.
- **Publication.** Recheck the workflow position and control winner under the current grant. Publish the permitted outcome once, with its projection, lifecycle records and any child terminal notice in the existing workflow commit. A stale owner can neither overwrite the election nor free a successor's grant.

#### Decision B — keep repair separate from business execution

Persist a private settlement duty per occurrence. Record the immutable intent identity, original group, elected scope result or workflow winner, control and workflow revisions, evidence, next check, failure reason and repair revision. Keep a dedicated indexed wake. An owner can defer an unresolved duty and yield the turn. A pending workflow final election disables new business entry. A local intent withholds only the dependent result. Neither creates a public workflow status or uses poison parking.

1. On recovery load the authoritative tail, intent and governance fact. With a matching receipt, advance the workflow once. With no receipt, retry the same conditional action only if all tickets and generations still belong to the intent and it remains permitted. An uncertain write never becomes an ambiguous business submission by inference.
2. On a partial or contradictory receipt, freeze the affected action and expose a bounded reason. Preserve the original winner. Missing tickets for a still-active owner follow the existing typed `LeaseLost` path. Missing tickets during a pending close require exact reconciliation. Never reconstruct capacity from counters.
3. The provider permits narrowly scoped, revision-checked repair bookkeeping and final publication under an elected outcome. The general failure-only gate cannot discard the wake or admit a different winner. Recheck with capped backoff, without business or poison charges. After a bounded attempt budget, retain a discoverable low-rate read-only probe. On a verified receipt schedule the current owner to complete publication. On verified intact ownership, authoritative absence of a conflicting receipt and continuing permission, automatically schedule a bounded retry of that same action. Keep the low-rate interval between failed retry batches across restart. This cannot initiate a trusted confirmation. Do not loop writes on permanent contradictions.
4. Operators can inspect redacted evidence under existing privileged access. Correct source availability or use an authorized offline recovery procedure. Only a current provider-fenced owner can revalidate original facts and clear the block. No operator can synthesize a receipt, change an election or force release. If the original facts cannot be established, the action stays blocked. Keep an audit of every disposition transition.

### 5. Apply one completion rule at every level

The reusable part of the parent-child model is the condition for returning a result. Scope inclusion determines which obligations must settle. A protected item waits for its own obligations. Elect a winning final decision before deferred cleanup. An unrecoverable root predicate failure elects `Failed` with its intent if CR-030 permits. Delay publication until every required obligation is closed or detached. The same failure on a branch remains local. A deadline arriving during cleanup preserves the root election but can still win over the local failure.

| Consumer | While disposition is pending | After proof |
|---|---|---|
| Ordinary continuation | Keep the dependent instruction unavailable | Continue after release or quarantine if the control winner permits |
| Sequential acquisition, next loop acquisition or parent acquisition after join | Retain the causal predecessor set | Require exact release of every predecessor on that path, including confirmed release of detached tickets. Independent siblings are outside this set. |
| ContinueAsNew | Check the entire generation | Reject rollover with any outstanding obligation, including quarantine, under MG-063 |
| Parallel branch | Preserve private outcome and sibling rights | Return once under the configured join policy |
| Bounded ForEach | Retain the item's admission slot, relinquish its parked path token | Commit item outcome and allow successor admission |
| Workflow observer | Preserve the preterminal projection and pending controls | Publish the final status and timestamp once |
| DAG parent | No child terminal fact or join notice yet. Release the run turn while waiting. | Join the exact committed child fact through the existing outbox and independent run turn |

Takeover checks the obligations required by each consumer. An unrelated blocked item cannot keep a settled sibling from returning its own slot. A pending branch result is local to its scope. It cannot become a global terminal election by itself. Both public joins wait for all outcomes. A failed branch or item never cancels its siblings. `WhenAll` fails only after all siblings settle and never invokes its success merge on failure. Preserve one failure directly. Use `SFE-JOIN-FAILED` with causes in authored order for multiple failures. `WhenAllOutcomes` receives ordered successes and failures. An ancestor stop suppresses both merges.

Settle or detach every affected occurrence first. Bounded governance I/O must yield to an independent sibling. Never block the only path token waiting for repair. Pass the parent's predecessor set into each new same-generation path and union the returned sets at join. Never pass one sibling's additions to another or carry those references through a cross-instance DAG edge. A later acquisition held behind quarantine keeps its own wake until exact confirmation or ancestor stop. Do not request fresh tickets while waiting. Unrelated cold waits retain their obligations. No new cross-stream coordination is required.

Honor an already elected workflow final outcome through cleanup. Otherwise retain the existing priority of a due workflow deadline, termination escalation and accepted cooperative cancellation. While known-live rollback continues, keep cancellation pending under the current control rules. A local result cannot defeat an intervening workflow-level winner. Stop, process death, owner expiry and review marks never establish external stop.

## Risks / Trade-offs

- A durable decision adds writes and storage. Co-locate related facts in existing fenced commits when possible. Keep business code and external I/O outside provider turns.
- Pending work must survive a pump claim and loss of its owner. Keep an independent wake, bounded retry and operator-visible reason. Put high-cardinality identities in authorized traces, outside metric labels.
- Clean retries require evidence that today's public step return may not carry. The distinction must survive serialization and replay. A correction limited to worker affinity would leave crash recovery undefined.
- Historical observations include both released and quarantined tickets at parent entry. Ordering on the earlier CI runs remains unproven. Avoid weakening the normal-release assertion to accept any reservation.

## Migration Plan

### Decision C — version the store and exclude old writers

Use a new, incompatible Durable writer protocol. The persisted workflow envelope carries the evidence policy identity, occurrence decisions, causal predecessor references and protected effect history. Provider authority stores the winning election and independent indexed recovery obligations. Governance retains the original immutable group and purpose-bound release or confirmation receipt. The [numbered amendments](artifacts/requirements-audit.md#proposed-numbered-amendments) specify atomic boundaries and compatibility checks.

Drain the predecessor cohort, reconcile unresolved work, isolate old writers and retain a tested backup. Start the new cohort on a fresh compatible store. No mixed-writer window, reinterpretation of historical failures, automatic conversion of pending effects or live downgrade. Validate all writers, including repair, callbacks and maintenance. Rollback before first admission may use the isolated predecessor. After admission use same-protocol forward recovery or restore an isolated compatible backup under a new incarnation after reconciling later effects. Only reconciled history inside the restored store can prove an inherited action. Check its original coordinates and require the current incarnation and fresh authority for every mutation. Reject old-store receipts arriving after rotation. Do not remint proof on restore. Preserve reserved capacity and block admission until post-backup activity, effects and capacity are accounted for.

## Review boundary

The maintainer approved decisions A–C and the exact contract at `22851599`. Implementation follows independent review of synchronization. No operator rollout, endurance campaign or issue closure follows from a document review.
