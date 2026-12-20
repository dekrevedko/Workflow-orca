# Protected execution lifecycle

**Draft for design review · no implementation approval**

## Context

A warehouse reserves one press and one crane. A routing condition throws before the first operation. An observer should learn that the job failed only after both units have been returned. A different job submits work to a machine and loses the reply. Until a trusted source can exclude further action, both units remain reserved even if the workflow has completed. The difference is what happened to the work. The identity of the worker handling the next instruction should have no bearing on that decision.

The [requirements audit](artifacts/requirements-audit.md) separates current contracts, historical rationale and implementation gaps. The [evidence and verification plan](artifacts/verification.md) distinguishes reproduced behavior from risks. OpenSpec deltas cover [runtime](specs/durable-runtime/spec.md), [persistence](specs/durable-persistence-and-outbox/spec.md) and [verification](specs/quality-and-verification/spec.md).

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

Use the existing lexical lease identity across all instructions. Bind the store incarnation, governance partition, instance, generation, fiber, scope entry, obligation, holder, protection token and original normalized request. Once reserved, retain the entire immutable grant including ticket IDs, pool, units and provider generation. Attach logical operation, policy ordinal, physical dispatch and applicable deadline only when they exist. A predicate has authored provenance and an occurrence, never a synthetic physical invocation. A later operation under the same lease cannot erase earlier unresolved work.

### 2. Recover from committed facts

| Evidence at takeover | Required behavior |
|---|---|
| Committed retry due later or waiting for capacity | Keep its wake, ordinal and eligibility. Start no new attempt clock until policy admission. Inherit the prior effect classification. |
| Admitted attempt with positive proof that entry was impossible | Revalidate controls, authority and original deadline. Dispatch once under the same coordinate if still eligible. |
| Dispatch may have occurred and the prior body may run | Preserve ambiguity and capacity. Exclude overlapping protected invocation. Follow CR-018 before any same-ordinal redispatch. |
| Exact return exists, result commit unknown | Reconcile the committed winner and tail first. Return can resolve physical overlap while the external effect remains uncertain. |
| Prior outcome already committed | Resume the committed next action. Never repeat a body to repair acknowledgement loss, a version conflict or cleanup. |

A clean ordinary retry needs both an elected retry and established prior disposition. A mere lack of a dispatch record is insufficient. Positive non-entry requires a protocol that durably separates eligibility from possible entry and fences the earlier writer. Treat historical in-flight markers conservatively. Only the current authority may commit the next decision. A late return belongs to its original dispatch and changes no grant.

Preserve local admission witnesses for same-process contention and delayed acknowledgements. They may postpone local entry. They cannot determine durable certainty. Store the prior disposition with the fenced decision that installs a new eligible attempt, before retiring the old dispatch as current. Reuse existing fields wherever their interpretation is unambiguous.

### 3. Choose how external effects are classified

**Recommendation for review.** Keep the current normal-completion contract where no earlier ambiguity exists. Accept engine-proven pre-entry failure and verified cleanup as definite. For an external submission with an unresolved outcome, preserve ambiguity. A general exception, a `StepResult.Failed`, matching retry output, SQL error code or physical return alone cannot certify rollback. Existing protection tokens and trusted stop confirmations retain their scope.

| Alternative | Consequence |
|---|---|
| Infer certainty from the worker or error type | Different workers can disagree. A lost acknowledgement can resemble a rollback. Reject. |
| Quarantine every retry | Known-clean retries eventually consume all capacity. Reject. |
| Require a causal disposition attached to the original decision | Placement-independent behavior, provided the source of evidence is trustworthy. Recommended. |

**Open decision A.** Specify which existing contracts can certify a completed rollback before introducing any new surface. For a controlled transaction, require authoritative evidence tied to the exact attempt that the transaction aborted and no independent work escaped. A general integration may need a trusted adapter to attest this. An unclassified external failure must remain conservative. If no existing mechanism conveys the fact, review a minimal provider-neutral contract separately before implementing automatic clean retries for that integration. A test-only oracle is insufficient for production. Unknown submissions require reconciliation through the existing supported stop or fence path once quarantined. Do not accept live `AmbiguousHeld` confirmation or silently broaden trust.

### 4. Settle the occurrence before exposing its outcome

The stages below describe workflow duties. They are not additional public lease phases.

```mermaid
flowchart TD
  A[Observe a protected exit] --> B[Elect and persist the intended outcome and recovery duty]
  B --> C{Prior effect resolved?}
  C -->|Yes| D[Close the exact group idempotently]
  D --> E{Matching release receipt?}
  E -->|Yes| H[Make the outcome available once]
  E -->|Missing or inconsistent| F[Keep evidence and block publication]
  F -->|Reconcile under the current grant| D
  C -->|Uncertain| G[Commit quarantine and retain all units]
  G --> H
  G -->|Trusted confirmation or effective fence| I[Release the exact group once]
```

- **Before acquisition.** A request selector can fail with no grant. A queued cancellation withdraws demand. If reservation won before activation, compensate the exact group once. Preserve the four existing acquisition barriers.
- **Definite exit.** Persist the elected outcome, failure provenance when applicable, original grant and outstanding duty. Keep the outcome unavailable. Close the group under the provider's existing lock order and revalidate the winning decision, current authority and full affected FIFO prefix. Require an exact ordinary release receipt. A stop-confirmation receipt cannot impersonate normal release.
- **Ambiguous exit.** Retain the live obligation while the scope remains recoverable. When detaching, commit `Quarantined` before dependent progression or atomically with the dependent outcome. Retain every unit. Only trusted causal confirmation or an effective end-to-end fence can later free the group. An unresolved governance write is a reconciliation problem, distinct from an ambiguous business effect.
- **Recovery.** If the close acknowledgement is lost, inspect the exact persisted receipt. Reissuing an idempotent close is safe only against that same intent and still-owned group. Reconciliation may find a newly admitted successor already using the units. Never infer failure from a nonzero pool count. Missing active tickets follow `LeaseLost` rules. A partial, stale or contradictory receipt preserves the duty and original evidence for repair.
- **Publication.** Recheck the workflow position and control winner under the current grant. Publish the permitted outcome once, with its projection, lifecycle records and any child terminal notice in the existing workflow commit. A stale owner can neither overwrite the election nor free a successor's grant.

**Open decision B.** Prefer a durable, observable blocked cleanup duty over reusing the general poison park after election. Preserve the elected outcome, expose the discrepancy and keep a bounded, independently discoverable recovery action. Existing `PendingFailure` can reject a park. Specify how repair is authorized and detected without introducing a manual force-release operation. A blocked duty must avoid hot retries and must survive restart.

### 5. Apply one completion rule at every level

The reusable part of the parent-child model is the condition for returning a result. Scope inclusion determines which obligations must settle. A protected item waits for its own obligations. A final workflow election waits for every obligation it must close or detach.

| Consumer | While disposition is pending | After proof |
|---|---|---|
| Linear continuation or another acquisition | Keep the next instruction unavailable | Continue under the original control winner |
| Parallel branch | Preserve private outcome and sibling rights | Return once under the configured join policy |
| Bounded ForEach | Retain the item's admission slot, relinquish its parked path token | Commit item outcome and allow successor admission |
| Workflow observer | Preserve the preterminal projection and pending controls | Publish the final status and timestamp once |
| DAG parent | No child terminal fact or join notice yet. Release the run turn while waiting. | Join the exact committed child fact through the existing outbox and independent run turn |

A pending branch result is local to its scope. It cannot become a global terminal election by itself. Preserve eligible sibling work, ordinary fail-fast behavior, `WhenAllOutcomes` ordering and suppression of joins on ancestor stop. If cancellation or failure terminates other protected branches, every affected occurrence must settle or detach first. Unrelated cold waits retain their obligations. No new cross-stream coordination is required.

Honor an already elected workflow final outcome through cleanup. Otherwise retain the existing priority of a due workflow deadline, termination escalation and accepted cooperative cancellation. While known-live rollback continues, keep cancellation pending under the current control rules. A local result cannot defeat an intervening workflow-level winner. Stop, process death, owner expiry and review marks never establish external stop.

## Risks / Trade-offs

- A durable decision adds writes and storage. Co-locate related facts in existing fenced commits when possible. Keep business code and external I/O outside provider turns.
- Pending work must survive a pump claim and loss of its owner. Keep an independent wake, bounded retry and operator-visible reason. Put high-cardinality identities in authorized traces, outside metric labels.
- Clean retries require evidence that today's public step return may not carry. The distinction must survive serialization and replay. A correction limited to worker affinity would leave crash recovery undefined.
- Current tests demonstrate two valid parent schedules. The historical landing order is unknown. Avoid weakening the normal-release assertion to accept any reservation.

## Migration Plan

**Open decision C.** First map evidence to the exact persisted formats and provider transactions. Prefer an additive representation only if older readers and writers cannot discard or misinterpret the duty. Otherwise require a versioned protocol, reject incompatible workers before mutation and use the coordinated drain, backup and fresh-store procedure. Preserve original binaries for the old store, restore under a fresh incarnation and retain historical evidence. No downgrade into a store containing new duties. No new schema or support commitment follows from this draft.

## Open Questions

1. Which trustworthy evidence can establish rollback before retry without adding an application-facing contract? See decision A.
2. How should an operator observe and repair inconsistent receipts while preserving the election and fencing? See decision B.
3. Can current provider representations preserve these facts across every write and replay? See decision C.

Approval of this design would allow preparation of the detailed contract amendments. Implementation remains a separate decision in the [task ledger](tasks.md).
