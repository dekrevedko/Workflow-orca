## Context

Depends on `version-workflow-and-event-contracts` and `select-compatible-workflow-workers` over execution-owner base `15b42f9e`. EV-011 protects a single payment reply. Buffered DefinitionFanout copies can progress independently but two instances cannot park on a shared key today. Merely dropping uniqueness reopens #84 and #85. Submitting one event ID with several routes conflicts by design.

## Goals / Non-Goals

Support explicit shared interest and exact exclusive replies in both modes. Preserve stable dispatch, deadline competition, one logical consumption per recipient and concrete types across restart. Exclude wildcard matching, arbitrary predicates, background business callbacks, history replay, dynamic subscriptions, broker dependencies and automatic conversion.

## Decisions

### Declare interest once, wait explicitly

Document 17 defines the proposed public additions. A named immutable WorkflowSubscription<T> lists concrete typed descriptors assignable to T. One descriptor also covers an exact subscription. A common interface may join InvoicePaid and InvoiceCancelled. The compiler closes the set by exact name/version, schema and trusted reader at registration. Reject duplicate member coordinates, conflicting mappings, missing generated metadata and unapproved payload shapes. Never add members through assembly discovery. Freeze the list in the workflow manifest. Contract inheritance describes reader compatibility only. Decode through the exact concrete descriptor, then project to T. Do not substitute a base descriptor for a typed payload or rely on JSON field coincidence.

Place Subscribe in the root prefix immediately after Init. Optional correlation selectors run on detached initialized state during Init, after Durable start commits. Durable persists the start, input and wake first under DR-011a. Activate resolved keys only in the later fenced successful Init/checkpoint commit before subsequent authored work. Ephemeral publishes them at the equivalent successful initialization point after provisional admission. A failed selector follows existing Init failure semantics with no visible registration. Retry before commit may reevaluate a pure selector. A shared-only broadcast before activation excludes this workflow. An earlier DefinitionFanout target retains its copy, assigned to the matching declaration or ordinary queue on activation before any wait. Exact exclusive replies retain their existing early path. Do not reevaluate on replacement or ContinueAsNew. Declaration itself never suspends, dispatches or interrupts work. Wait(subscription) may occur on the root or in root conditionals and loops. Each occurrence has a fresh wait ID and optional positive timeout. Preserve ordinary dynamic waits, branch/item and lease surfaces. Unused declarations receive a build error. Enforce one subscription per concrete event coordinate per definition in the first release. Use one family if related event sets overlap. Reject duplicate names and ambiguous competing consumers before registration. No priority based on declaration order.

Persist one subscription key, resolved filter and verified reference to the complete nominal member map before matching. Pin the selected concrete proof on the winning match and propagate it through restart. Validate the requested family, name and complete concrete binding set, rejecting wider or different lookalikes before decode. A passive declaration is absent from ActiveWaits. One active family occurrence has one ID, authored location, full member list, nullable filter and deadline at one snapshot revision under MG-080.

The public event envelope exposes the concrete event identity and checked payload projection for a matched subscription. Ordinary exact access, causation, first-step lifetime, structural instructions and terminal tail consumption follow EV-022. A timed-out wait loses its claim on the occurrence without deleting the accepted signal. An instance-wide subscription survives until the winning terminal commit removes it. At terminal, disable matching and classify residual deliveries as observable undeliverable through bounded recoverable cleanup. No new subscriber is formed by rollover.

### One acceptance, explicit audience

| Route | Eligible consumers |
|---|---|
| Direct, Correlation, StartOrDeliver | Unchanged exclusive semantics. Correlation retains an unbound reply when no waiter is active. |
| DefinitionFanout | Existing stable snapshot across all current nonterminal versions of one definition, including targets not yet waiting. If a declared shared subscription matches, assign that target copy only to it. Otherwise retain existing ordinary exact behavior. |
| Subscriptions with no reply definition | All matching current shared declarations in the application store. Never synthesize a reply. |
| Subscriptions with a reply definition | One ordinary exclusive correlation route for that definition, plus matching shared declarations in other definitions. Exclude the entire reply definition from the shared audience, even when the reply owner has yet to register. |

For example, publish InvoiceCreated with correlation C1. The payment producer emits InvoicePaid with a fresh E2 and echoes C1. A single Subscriptions route names Invoice as reply definition. The audit family gets its own E2 delivery. Invoice claims the reply when its wait exists. A different payment cycle needs a fresh correlation. Business receipts still deduplicate by payment identity. Observers in the reply definition require a separate observer definition. This exclusion prevents double consumption when the eventual reply target is unknown at acceptance.

### External ingress without a workflow target

An HTTP handler or Rebus consumer can inject IWorkflowEventIngress on a Durable ingress host without registering workflow definitions. Use the trusted concrete reader and event contract. This example uses the proposed fifth route.

```csharp
var envelope = WorkflowInboundEvent<InvoicePaid>.Create(
    invoicePaidV1, eventId, correlationId, causationEventId, occurredAt,
    new WorkflowEventRoute.Subscriptions(), payment);

var result = await ingress.AcceptAsync(envelope, ct);
```

Map the original event and occurrence identifiers consistently across retries. Acknowledge only Accepted or Duplicate. The sender supplies no definition ID, workflow CLR type or subscriber list. Every active matching declaration receives one copy. Empty membership is accepted and has no future replay or dead letter. For an early exclusive reply, use Correlation with a definition ID or the combined Subscriptions route with a reply definition. Ephemeral has no external ingress.

### Delivery identity before storage rollout

Apply [the recovery contract](../manage-workflow-dead-letters/design.md) when implementing section 3. Acceptance creates one immutable identity per selected target and a distinct identity for an optional reply. Keep the original envelope reference, target or unbound slot, ordering key, binding history, revision, attempt evidence and final disposition. Bind an unknown recipient or a pre-Init declaration at most once through normal routing. At failed exclusive handoff, preserve the original candidate instance and WaitId only under a verified wait revision and owner fence. Missing proof precludes administrative redelivery. Retain these facts through terminal cleanup and redelivery. An operator can then distinguish two failed copies of one event without rerouting either. Ephemeral retains its process-local limits.

### Concurrency, failure and storage

Persist one immutable envelope, its normalized identity and a frozen recipient list. Reuse existing per-target records with an immutable subscription key and concrete binding. Reserve pre-Init fanout copies against target capacity until assignment. A route-level reply is a separate obligation under the same root. Enforce uniqueness of event and target and one unresolved reply per event. In a single transaction serialize identity before rejection, route revisions, subscription membership, start/terminal changes, target set and delivery creation. Take shared route and catalog keys in canonical order before sorted instance authorities, then workflow rows, governance and receipts. Use a keyed membership revision or serializable predicate including empty membership. Retry on drift or a newly needed earlier key. No user code under lock. Duplicate uses the original list even after all recipients terminate. Changed content conflicts. Cap the entire acceptance at 1024 deliveries including a potential reply. Reject excess atomically with FanoutLimitExceeded. Empty membership without a reply is valid.

Distinguish exclusive, shared and per-instance fanout candidate keys before selecting the oldest eligible record. For an unfiltered family, order across all member contracts and correlations. One per-target subscription revision must cover all candidate copies, including empty observations. Revalidate matching membership and ordered route revisions in registration, inline and pump paths. Commit each match, wait dismissal, timer cancellation, retained resume and inbox progression under the exact owner fence. A competing event, cancellation or timeout cannot consume the same wait. Preserve accepted unmatched copies across recovery. Each recipient independently progresses or reaches observable failure. Never charge contention or absent local support to failure counters. Keep the identity receipt through terminal cleanup under existing retention rules.

Bound outstanding shared copies per target by an internal initial ceiling of 1024. Apply backpressure before accepting a new event if any selected shared target is full. Return an exceptional retryable capacity error with no mutation. Replays of owned events take priority. Before acceptance a full offline observer can block even the combined reply. Use Correlation alone for independently available critical replies. A failed admission freezes nothing and retries recompute membership. Use indexed matching by contract and optional resolved correlation, not an application collection scan. Track backlog age and terminal cleanup independently.

### Engine and transport scope

Ephemeral uses its existing internal process-local delivery entry. Under the routing gate reserve capacity and pins for all selected targets or none. Publish a route-level receipt (event ID, fingerprint and frozen targets) together with the local pending references before releasing the gate. Never wait on an owner or invoke author code under the gate. Cancellation before publication rolls back all reservations. After publication only the caller stops waiting, target work drains or receives terminal disposition. Release pins at disposition. Limit unresolved shared receipts to 4096 per host. Refuse new unique admissions at this limit after duplicate checks. On final consumption or terminal disposition, move the receipt to a separate window of the last 4096 completions, even while the workflow remains alive. Empty sets settle immediately. Evict the receipt and associated per-target deduplication keys together under the gate. Replay after eviction is a new local admission and may select different targets. Only the internal Ephemeral combined route requires an active exclusive local waiter. Without one, its outcome is NoActiveWait and no local copies are inserted. Durable correlation delivery still buffers a reply before its wait exists. Serialize exact deduplication and insertion per target, including competing changed-cause deliveries. Enforce local capacity before ownership, never report durable acknowledgement and preserve shutdown/retention pins. No public Ephemeral bus. Durable adapter endpoints subscribe to concrete contracts once per endpoint. Map transport IDs, original occurrence time, cause and business correlation explicitly. Acknowledge only Accepted or Duplicate. Reuse the same event ID on every outbox resend. A Rebus-style integration is an adapter, never one queue per instance.

## Risks / Trade-offs

A shared subscription can accumulate messages when no step consumes them. Qualify backpressure, terminal cleanup and slow-consumer isolation. Explicit membership costs a fanout write per receiver but enables independent recovery. Freezing types requires new workflow versions for new families and protects already-running instances. Captured selectors trade automatic retargeting for deterministic recovery.

## Migration Plan

Introduce the fifth route only after compatible consumers, membership indexes, checkpoints and writers are provisioned together under the catalog cutover. Existing declarations have empty shared membership. Use a fresh store or verified migration of original exclusive waits and unresolved receipts. Keep existing exact calls source compatible. Never roll back to a reader that cannot preserve new route or wait records. Fence senders and drain or roll forward after first acceptance.

## Open Questions

Measure target capacity and dispatch throughput before release. Any later extension to subscription lifetimes or cross-application audiences requires separate review.
