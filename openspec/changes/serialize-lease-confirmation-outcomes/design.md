## Context

A stop confirmation has two commits. The provider accepts a trusted confirmation, releases the original group and records the duty to finish. The workflow owner later records that release in its checkpoint. In between, a valid provider receipt can coexist with a quarantined workflow entry. The two records answer different questions.

On master `819ba150`, `DurableResourceLeaseRecovery.ConfirmProtectedWorkStoppedAsync` can lose all eight checkpoint attempts to the same live grant. In [controlled experiments](artifacts/investigation.md) the version stayed at 24. Recovery succeeded despite the exception returned to the caller. The [proposed amendments](artifacts/contracts.md) define the boundary.

## Goals / Non-Goals

**Goals**

- Report the correct winning result even while another worker owns publication. Allow a trusted retry from another host and preserve one release, one matching closure and one eligible successor admission.
- Use the same decision rules across providers and keep recovery available after cancellation, timeout, terminality or host loss.

**Non-goals**

- No distributed state-machine service, new queue, background worker, public API, setting, schema, alternate lease protocol or engine-wide rewrite. Preserve all required data and existing eligibility rules.
- The pre-acceptance stale-head fix and its R06 case remain on the Stage 2 branch. Four integration test setup fixes are independent of these semantics.

## Decisions

### 1. Separate the provider result from the repair action

The provider transaction serializes confirmation identity and ticket release. Preserve MG-064 precedence at that boundary. Existing authority and governance locks, grant validation and journal ordering remain mandatory. Eligibility evaluated outside that transaction can go stale.

| Authoritative observation | Caller result | Workflow action |
|---|---|---|
| ID bound to another token | `ConfirmationConflict` | No mutation for this request |
| Already verified acceptance for this token | `AlreadyConfirmed` | Reconcile the winning ID if needed |
| Still live, including ambiguous lexical ownership | `NotConfirmable` | No release |
| Eligible quarantine, unused ID, this call won the commit | `Released` | Attempt or defer exact closure |
| Normal release, unknown or retention-purged token | `TokenNotFound` | No release |
| Read failure or acknowledgement unknown | Preserve error or caller cancellation | Retry with the same ID to resolve uncertainty |

Keep the winning result local to the call that received the authoritative provider commit. Seeing the same ID on a later read does not prove this invocation won. Once proven, the first call retains `Released` even if a different worker finishes publication first. A replay with another free ID does not bind it. An authenticated prior receipt may answer replay independently of a missing historical display. A contradictory binding or unverified input must never authorize release or close the workflow.

### 2. Make transition eligibility explicit

Use a small pure decision function with typed inputs and explicit outcomes. Normalize the existing command result at the point where `DurableCommandRuntime.RunAsync` knows whether it acquired a grant. Carry a typed reason through `CommitReleasedTombstoneAsync` instead of discarding it in a bare `Conflict`. A failed take can also mean retirement, a control election, evidence inspection or a partition mismatch. Verify the reason under authority and classify unknowns conservatively. Never parse exception messages.

The decision consumes facts, returns the result and a requested action, and performs no I/O. The executor validates every write against current store state. See [comparison and prototype](artifacts/transition-model.md). A generic state machine would still require these checks.

| Repair observation after acceptance | Permitted action |
|---|---|
| Matching receipt and current detached grant, owner available | Attempt one fenced checkpoint update at the expected version |
| Matching receipt, occupied grant and durable repair pending | Return the proven result, leave work to the eligible owner |
| Stale version or owner turnover | Reload current checkpoint, binding, receipt, original grant and repair state within the existing contention budget |
| Already closed with the winning ID and matching evidence | Return the proven result without another append |
| Stop election in progress with proven pending work | Preserve stop priority and the pending repair for the next eligible turn |
| Incomplete or inconsistent proof | Preserve evidence, forbid unverified publication and surface the existing uncertainty or integrity path where the outcome is unproven |

Apply the same decision to the fresh and retained receipt paths. Treat repairing a legacy losing ID as its existing separate, fenced correction. Keep normal release reconciliation distinct. Do not turn every conflict into a successful result. If another actor clears pending work between observations, revalidate the matching closure before deciding. If no consistent proof is available after bounded reload, preserve the unresolved state and surface the error. No unconditional delay, retry-limit increase or second provider release.

### 3. Keep publication recoverable without a caller

`GovernanceFence.Signal` already records the disposition and pending token. Require the accepted confirmation ID, original holder, workflow, token, ticket identities and generations, release evidence, capacity change, promotions and pending duty to agree at the same provider commit. A token in the pending set alone cannot authenticate release. Preserve original grant reconstruction and complete-group checks, including the R06 partial-cache controls. A valid provider acceptance remains authoritative even when an incomplete subsequent display prevents immediate publication.

An eligible owner reloads the current checkpoint and full release proof through the existing `ReconcileReleaseGapsAsync` path. A checkpoint may have advanced while retaining the same detached group. Match the full original grant, never the current capacity balance or a promoted ticket. The fenced checkpoint batch stores the original accepted ID and removes only the matching pending token. A stale owner cannot clear it. Retain the independent wake through shutdown, lease expiry, deadline and terminal cleanup. Keep the existing admission restrictions on work dependent on that publication. Physical execution and ordinary lexical release gain no new route to confirmation.

Cancellation before acceptance leaves no inferred release. A cancelled caller or lost reply after commit cannot rescind the receipt. A successor can discover the pending duty without the original worker, its process memory, a subscription or another external confirmation. Preserve the existing cancellation exception contract. A terminal result remains unchanged by repair.

### 4. Use the existing store boundaries

| Provider | Atomicity and recovery proof |
|---|---|
| InMemory | Exercise the existing authority and aggregate critical sections. Rebuild services on the same backing store. Process loss of volatile data is outside its guarantee. |
| PostgreSQL | Preserve the transaction and authority row fencing, protected position and pending-token discovery. Reopen independent sessions after killing the confirmer and prove fresh-host repair. |
| SQL Server | Preserve the same logical transaction, existing lock order, authority fencing and recovery selection. Reopen independent connections and exercise the same failure cuts. |

Use current indexed discovery and existing retry and retention policies. Keep the caller independent of local notifications and of a remote owner's response. A provider-specific change needs evidence that its current atomic write or discovery falls short.

## Risks / Trade-offs

- **False success** — test missing, stale and contradictory proof, wrong tickets, partial receipts, normal release and losing confirmation IDs. Only authoritative acceptance can determine success.
- **Deferred visibility** — document that capacity can be free while diagnostics show quarantine. Distinguish a confirmed release from a completed checkpoint in evidence and diagnostics.
- **Lost work** — interrupt after provider commit and after checkpoint commit before reply. Prove restart without client retry and verify cleanup cannot purge pending evidence.
- **Overlapping work** — retain the Stage 2 pre-commit test separately and regenerate combined qualification inputs after integration. No shared inventory hashes are copied between branches.

## Migration Plan

Adopt the numbered and OpenSpec contracts together after review. Add deterministic failing tests before runtime edits. Keep public signatures and persisted data stable. Qualify retained receipts and pending repairs on each provider. Rollback to the previous reader preserves records but can restore the misleading exception under contention. Drain or verify pending repairs during rollback and retain the ordinary recovery path.

## Open Questions

No new policy choice is required. The exact conflict that produced the historical four-wave `TokenNotFound` remains unobserved. Track that attribution separately from this design.
