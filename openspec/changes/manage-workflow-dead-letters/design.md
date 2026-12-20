## Context

In the [proposal](proposal.md), payment event E123 reaches Invoice and Audit. Invoice consumes it and Audit fails. Replaying the transport envelope returns Duplicate under EV-031. Giving the same payload a fresh ID could pay Invoice twice. Recovery therefore operates on the original Audit delivery. The current provider already records poison for inbox and outbox work. Its maintenance port only inspects, archives and purges instances.

This fourth change builds on versioned contracts, compatible worker selection and [typed subscriptions](../support-typed-event-subscriptions/design.md). Implement DU-082 storage with the subscription work, then enable recovery after worker checks and all provider guarantees are available.

## Goals / Non-Goals

Give operators an auditable answer for each failed delivery and one safe means to retry it. Reuse the durable database. Preserve owner fencing, existing acknowledgements and independent dispatch. Exclude workflow retries, execution history rewrites, lease quarantine, internal continuations, DAG notices, general replay, broker administration and payload editing. Ephemeral provides local diagnostics within the existing retention window and no persistent recovery commands.

## Decisions

### Track a delivery and its failure episodes

Use an indexed view over provider-owned records. A separate queue would need another atomic handoff and duplicate payload retention. A durable identifier is scoped to the application store and direction. Pin the store incarnation in every command. For ingress, allocate one immutable delivery ID per obligation on first acceptance. This includes each fanout target, exclusive reply slot or start route. For outbound, use the original external workflow-event outbox record ID. EventId alone is insufficient. An empty audience with no reply creates no obligation.

Keep the immutable envelope or protected reference, fingerprint, schema and nominal binding references, route, occurrence time, order, correlation, cause, target definition/version and instance when known, subscription or wait evidence, and any start-intent link. Normal routing records each previously unknown binding once. Never deduce one from current registrations. Store monotonic revision, recovery generation, claim and attempt history, first and last failure times, bounded reason code and protected diagnostic detail. Identify a failure episode by delivery and generation. Only one episode can be open per delivery.

| Observation | Durable action |
|---|---|
| Invalid before acceptance | Return the defined rejection. No owned copy exists. |
| No matching wait, missing local codec or worker, ownership contention | Keep discoverable, preserve wake and budgets, report oldest pending age. |
| Confirmed retryable delivery or dispatch failure | Back off per obligation within the applicable durable failure limit below. |
| Proven permanent fault or exhausted delivery attempts before consumption | Commit Poisoned and open one dead letter, preserving the last attempt and audit together. Stop automatic retries for that generation. |
| Target terminal before consumption | Record Undeliverable and open one closure-only episode. Release any outstanding slot exactly once. |
| Match committed, later workflow step fails | Keep the event consumed. Apply ordinary workflow failure policy. |

Poison is terminal for the failed generation. It releases pending delivery capacity once, retaining the original receipt and evidence. A terminal target discovered after poison also forbids redelivery. A successful sibling never reopens. No missing reader, unmatched reply or elapsed retention interval alone can turn accepted work into poison.

### Bound automated retries

Retain the bounded inbox handoff policy. Change the currently unbounded retry path for external workflow-event dispatch only. Persist a positive, finite maximum failure count on the original publication and copy it into each recovery generation. Apply the same limit and counter to automatic and manual dispatch. Count one committed retryable adapter result or non-cancellation adapter exception per exact attempt. Below the limit persist backoff. At the limit atomically poison and open the episode. Permanent failure does this immediately. Restart, claim expiration and administrative retries cannot reset the current generation. An explicitly approved redrive alone creates a fresh budget.

Claims, lost authority, missing local mappings, cancellation, duplicate settlement and provider failures do not count as delivery failures. Before calling the adapter durably record that this attempt may send. Persist any uncertainty across release, exception or lost acknowledgement. An abandoned marker alone is no evidence of a failed or successful send. Recovery of ordinary dispatch follows the existing at-least-once rule with the same EventId. Apply the stricter resend checks below to every attempt of an administrative redrive.

### Keep administration separate from workflow commands

Expose an advanced provider port, IWorkflowDeadLetterStore, behind an authenticated operator boundary. Use the existing maintenance policy. The host supplies verified scope and actor independently of request data. The application surface in document 17 stays unchanged.

| Operation | Minimum semantics |
|---|---|
| QueryAsync | Bounded cursor pages with immutable failure time and episode ID as sort key. Scope filters before paging. Filter by direction, status, reason, version, target or event. |
| GetAsync | One episode, revision, delivery coordinates, attempts and resolution history. Return safe metadata by default. |
| RedriveAsync | Schedule one eligible obligation for normal processing. Success means queued, with no promise of consumption or external delivery. |
| ResolveAsync | Close one open episode with an explicit reason such as intentionally discarded or externally reconciled. Preserve true delivery outcome. |

Deny by default. Authorize metadata access, sensitive detail or payload inspection, redelivery and resolution separately. Recheck scope on every page and replay. Never leak cross-scope existence or include payloads in logs, default diagnostics or audit. Use provider time, verified actor, bounded rationale, operation, delivery and episode, expected and resulting revisions, outcome and request ID for immutable audit. Audit privileged reads and denied attempts without exposing protected data. Export bounded aggregate counts and age by direction and disposition.

### Serialize recovery and resolution

Require a unique command ID within scope and incarnation, exact episode and expected revision. After authorization, check the stored command receipt before testing current state. Identical actor and request return the committed outcome. Reuse with changed arguments conflicts. Reject stale, ineligible and already settled targets without changing delivery state. Persist definitive decisions and audit atomically. On a failed transaction retry the same ID. A fresh decision after a recorded refusal requires a fresh ID.

Prepare schema and target checks outside locks. Revalidate them at commit in PR-080 key order using the exact instance authority for inbox work and a conditional generation and dispatch claim check for external outbox work. Recheck terminal, cancellation, deadline, prior consumption, capacity, other active claims and binding revisions. For a still-unbound reply or start, serialize resolution under maintenance authorization and the exact route, intent and delivery revisions against binding and cleanup. No instance grant exists. On a binding race reject the stale request and preserve independent starts. Administrative resolution of a terminal record uses its terminal revision and maintenance authority without activating a workflow. No user callbacks under lock. On contention, reload and revalidate or report conflict. A competing operator, cleanup, timeout or normal completion cannot produce a second winner.

For redelivery close the failed episode as Redriven, increment generation, reserve capacity, restore the original delivery to Pending and commit its recoverable wake or dispatch eligibility plus audit and receipt in one transaction. Keep the original ordering key among currently eligible copies. Never undo a later commit. Start a new bounded failure budget and preserve counters for all previous generations. Reject stale workers using generation, revision and any applicable exact attempt or grant, including on claim release. Disallow legacy event-only and state-only settlement paths. Repeated failure opens a distinct episode. Resolution closes the episode as Resolved without scheduling work or claiming business success. It never cancels an independent start, wait, workflow or sibling obligation.

### Constrain the destination

On a failed handoff record the exact original candidate instance and WaitId only with verified wait revision and owner fence, atomically with the failed attempt or poison. Preserve that proof across retries. If no exclusive candidate can be proven, never reconstruct one from the current correlation index. This evidence restricts repair and does not reserve an ordinary wait.

Redeliver only a verifiable unchanged record. Require the original instance and still-live subscription binding, or the exact original active exclusive wait when there is no subscription. A later wait reusing the same correlation cannot inherit the repair. Keep this constraint on the pending record through matching and restart. If the pinned destination expires before the match, settle it as Undeliverable. Redelivery of an already bound subscription can reach a subsequent eligible wait for that same subscription under its original lifetime. It cannot recreate an expired wait. When a pinned exclusive wait ends through timeout, cancellation, a competing event or another transition, retire the unmatched redrive at that commit or atomically schedule bounded recoverable cleanup, even if no future wait occurs. Do the same on terminalization or loss of a subscription binding. Open one closure-only Undeliverable episode and free any pending slot exactly once. If the generation already has an open poison episode, mark that episode closure-only without reopening a resolved one. A single wait timeout leaves the shared subscription and its pending copies intact.

Unbound replies, unresolved start intents, unknown pre-Init assignments, unreadable bytes and lost binding proofs remain inspectable and resolution-only until an original destination and valid bytes can be proved. Never guess a target or initiate a new start. No redelivery of an applied record, an active claim or a terminal target. Normal pending work continues to bind by the original routing rules. Correcting an event requires a separate producer decision with a new ID and causal link.

An outbound redelivery requires the original committed publication, its exact transport destination binding and verified contract. A completed publishing workflow does not revoke its committed external obligations. Preserve EventId across dispatch attempts. If the sink may already have acted, require documented downstream idempotency or reconciliation proving safe resend. Bind the trusted logical destination at publication where available. Carry the authorized mapping and safety evidence into the new generation. Filter by mapping before claim, then recheck on reclaim and immediately before every actual send, including after host replacement. Invoke only the verified immutable mapping. Local absence defers. A proven destination change, an expired safety guarantee or an unsafe earlier attempt blocks the send and opens an observable failure. Downstream deduplication must cover outstanding and possible delayed sends for this identity. Reconciliation without such protection requires fencing or quiescence of all prior senders and proof of no prior effect. A negative lookup or expired local claim alone is insufficient. Otherwise allow inspection and resolution only. Transport delivery remains at least once. A Rebus adapter acknowledges inbound Accepted or Duplicate under EV-032. Broker errors before acceptance stay with the transport.

## Risks / Trade-offs

- Poison frees a pending slot so redelivery can encounter a full target. Refuse the command without losing the open episode or blocking other targets. No bulk replay.
- Unresolved evidence grows. Index open episodes, alert on age and preserve references until operator resolution. Redriven work remains protected until settlement. Maintenance may reclaim protected payloads only after all sibling, start, recovery, legal retention and audit obligations clear. Retain identity, disposition, command receipts and the required audit history. Resolution alone does not authorize purge.
- Without destination proof recovery is deliberately conservative. Provide actionable rejection codes and an operator runbook. Never substitute a different consumer.

## Migration Plan

Provision keys, history, indexes, reference checks and payload access controls with the coordinated PR-080 cutover. Reject providers or old writers lacking the format. Drain or explicitly migrate and verify active records. Records with incomplete history retain an inspection-only or resolution-only classification as appropriate. Enable read access first, then single-record commands after parity and crash tests. Rollback disables commands and keeps the new records readable. After the first write, roll forward or use a verified migration. Preserve the existing support tiers.

## Open Questions

Benchmark cursor indexes, audit storage growth and alert thresholds before enabling operator access. Deployment policy supplies role bindings and any additional retention periods.
