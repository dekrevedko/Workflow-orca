# Proposed numbered amendments for local execution and worker refill

These are candidate insertions on e3cbc598, alongside the [three additions](../specs/durable-runtime/spec.md). They have no effect until approved and synchronized. Use the [source map](../../../../docs/normative-source-map.md) to trace durable-runtime to documents 06 and 16. Keep the current public declarations unchanged.

## Existing obligations to preserve

- [CR-040–044](../../../../docs/specs/04-requirements-core-runtime.md) and [CP-001](../../../../docs/specs/08-requirements-composition.md) serialize mutation and schedule local cooperative fibers. [DU-060](../../../../docs/specs/06-requirements-durable-execution.md) already permits recovery by another compatible worker. The [canonical runtime](../../../specs/durable-runtime/spec.md) requires an independent next action. A local grant and a durable outbox claim have different lifetimes.
- [DR-030–036, DR-051 and DR-080–082](../../../../docs/specs/16-requirements-durable-driver.md) control advancement, claim disposition, retries, worker selection and bounded admission. [NF-031 and ownership timing](../../../../docs/specs/11-non-functional-requirements.md) retain separate application, worker and physical limits. New turns cannot evade a mandatory yield or change the authorized operation or retry count.

## Insert after DU-084 in document 06

### DU-085 Local execution and portable continuation

Ephemeral instances SHALL remain process-local. Durable execution SHALL prefer a responsive eligible owner while the current turn permits local progress. A Durable instance SHALL have at most one live business execution authority with cooperative local fibers. A cold wait SHALL release its grant after commit. Resumption MAY occur on another compatible host after a safe handoff under DU-060. Placement SHALL NOT require peer communication, host pinning or a DAG for standalone instances. A DAG MAY distribute independent child instances across hosts. A helper handling controls, events, notifications or cleanup SHALL NOT gain business dispatch authority from that role.

## Insert after DR-082 in document 16

### DR-083 Bounded follow-up after a committed segment

Every local, claimed or recovered successor SHALL use one decision rule. A committed dispatch admission permits an immediate validated attempt to dispatch. A ready retry requires its own committed admission before entry. Each extra segment SHALL use a fresh serialized decision under live authority for the exact committed coordinates and eligibility. Check generation, operation, attempt, binding, pending controls, settlement, lease and applicable absolute deadlines before dispatch. An admitted policy retry SHALL advance the ordinal once and establish its attempt deadline at admission. A permitted recovery redispatch SHALL retain the existing attempt and deadline under CR-019 and CR-081. Count each new segment in the same visit, including driver-internal loops and generation changes. If an exhausted segment also signals an admission, the hard yield SHALL take precedence. Release the lane and host turn, preserve the admission and require a fresh fair scheduling opportunity. Yield at the first applicable budget or mandatory boundary and preserve the durable recovery duty. A host MAY favor the same worker only within that bounded policy. An extra segment SHALL NOT extend an exhausted turn, reset an absolute deadline or count as a business retry by itself.

### DR-084 Capacity reuse and discovery

Ordinary claims and expired-owner recovery SHALL share the host continuation concurrency limit. Bound reservations and tracked work. Release unused capacity on every path. At the next scheduling opportunity a free worker SHALL be available to eligible work without waiting for unrelated active groups to finish. Under the existing progress assumptions, fairly rotate through eligible sources and keys. Preserve conditional per-delivery settlement, independent control service, backoff and bounded drain. After a committed runnable obligation a coalesced local signal MAY wake ordinary discovery. Receipt of a signal SHALL require normal eligibility and ownership checks. Loss, duplication, overload or persistent local traffic SHALL NOT suppress periodic or expired-owner discovery.

## Append to “Ownership amendment to the selected-mode matrix” in [document 17](../../../../docs/specs/17-selected-mode-capability-matrix.md)

Execution locality follows DU-085 and DR-083–084. The unit of Durable placement is the instance. Separate DAG children MAY run simultaneously on different eligible hosts. Local Parallel and ForEach SHALL retain cooperative scheduling and existing ordering. No new application message kind, configuration or host-affinity promise is introduced.

## Append to [document 12](../../../../docs/specs/12-acceptance-criteria.md)

- **AC-676** Exercise the same delayed retry and zero-delay admission through ordinary and recovered paths with a blocked sibling and a free slot. Assert entry before sibling release when eligible, one winning result, exact physical attempt sequence and identity, and no entry after an expired deadline or winning cancellation.
- **AC-677** Saturate and release the worker budget with duplicate keys, a hot key, recovery and unrelated work. Assert bounded prefetch, fairness, no unresolved unowned claims, unchanged business failure budgets for scheduling and serviceable controls through stop and shutdown.
- **AC-678** With a healthy owner, lose, duplicate and flood local signals. Assert no extra entry or delivery acknowledgement due solely to a wake. Separately crash before and after possible physical entry. Require compatible takeover without peer connectivity. For permitted recovery redispatch preserve the operation, ordinal, deadline and failure budget, require a fresh physical identity and CR-081 protection, reject stale commits and permit at most one winning outcome. Keep independent-instance progress and the existing Ephemeral and DAG controls.

## Adoption crosswalk

| OpenSpec addition | Numbered contract | Evidence |
|---|---|---|
| Local continuation decisions survive changes of execution owner | DU-085, DR-083, matrix | AC-676, AC-678 |
| Continuation admission reuses free workers fairly | DR-084 | AC-676, AC-677 |
| Local continuation notifications are advisory | DR-084 | AC-678 |

Adoption updates both normative trees and their source-map trace. Keep all predecessor evidence, recompute the pending inventory and retain each unrelated pending requirement. The [acceptance matrix](verification.md) distinguishes the requested guarantees from timing observations.
