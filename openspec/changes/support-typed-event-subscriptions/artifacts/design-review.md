# Independent design review for both engines

On 2026-12-19 three independent read-only agents approved the amended designs over execution-owner revision `15b42f9e7a1b70e5ab97dea432da1a236700d14d`. Each reviewed a different failure mode across the dependent changes, raised findings and checked corrections. The decision permits implementation planning for Ephemeral and Durable. It provides no runtime, provider, release or external maintainer approval.

## Apply in dependency order

| Change | Scope | Open implementation tasks |
|---|---|---:|
| [Version workflow and event contracts](../../version-workflow-and-event-contracts/design.md) | Identity, compatible payload access and stored manifests | 12 |
| [Select compatible workflow workers](../../select-compatible-workflow-workers/design.md) | Selection, execution, handoff, dispatch and recovery | 13 |
| [Support typed event subscriptions](../design.md) | Declarations, routing, consumption and bounded local delivery | 14 |

## Findings and dispositions

### Catalog and compatibility · approved after revision

The catalog reviewer identified same-shape role swaps, missing explicit codec bindings, ambiguity between a signal and an empty payload, and incomplete identity checks. CR-080, DU-080–081, DR-080–081, EV-071 and document 17 now distinguish nominal readers by role and family member from stable wire schemas. Callback-only readers and writers require explicit trusted registration. An untyped signal cannot authorize a typed read. Compare the event schema and any start-input schema on admission and duplicate checks. Carry the actual required reader through checkpoints.

### Distributed workers · approved after revision

The worker reviewer found that an older worker could poison a newer pending start or dispatch, and that a valid initial claim could lose reader compatibility at resume. Filter eligible work before limiting and claiming it, then revalidate capabilities and the owner fence. Defer unsupported work without charging failure counters. Cover initial starts, dynamic payload proofs, inbox continuations, wake recovery and outbox publication. Separate code-free control and DAG coordination from operations that require user code. Verify fair scanning, handoff and provider rejection of incomplete claim paths.

### Routing and subscription lifetime · approved after two revisions

The subscription reviewer found an incorrect start boundary, incomplete family snapshots and a possible admission stall. Durable commits start before Init. Resolve selectors during Init and activate shared interest only at the successful fenced checkpoint. Preserve earlier definition fanout copies. MG-080 retains one occurrence, optional correlation, complete member set and deadline. Match the oldest eligible concrete delivery. For Ephemeral, only unresolved receipts consume admission capacity. After settlement, keep a separate 4096-entry deduplication window and evict the related target keys together. AC-662 and task 2.3 require 4097 sequential deliveries, an unrelated admission and replay after eviction.

## Boundaries to verify during implementation

- A full shared target may delay a combined reply before admission. Use the existing correlation route alone when a critical reply needs independent availability.
- Replays after local receipt eviction can reach a new audience. Durable transport retries must preserve event identity. External effects still require business idempotency.
- Follow the three task ledgers and AC-654–664. Verify mixed deployments, crash recovery, real provider behavior, generated metadata, transport redelivery and implementation reviews. No runtime task was marked complete during design.

## Recorded inputs

The following digests identify the written package after review, including editorial links and OpenSpec list formatting. For each group, hash the UTF-8, LF-normalized contents of every file with SHA-256. Join the repository-relative path, a tab, the lowercase hexadecimal hash and one LF in ordinal path order. Hash those UTF-8 rows with SHA-256. Each change includes its proposal, design, task list and capability deltas. The canonical group includes the eleven amended document files and seven live specs in the [history fixture](../../../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/typed-event-canonical.json).

| Group | Files | SHA-256 |
|---|---:|---|
| version-workflow-and-event-contracts | 5 | `a56504ef8c606832ec7ecaf88a42e06db47d71e4ba88870fb338b66d7a931b06` |
| select-compatible-workflow-workers | 7 | `4177a5d85aa6d56981d1a0e4806c1e731b11d87214983407e805ae3c354aad1d` |
| support-typed-event-subscriptions | 8 | `0b8e5b8372441e52161a216d9473fa88072fbeb897bd038684fb384ec2bcaecf` |
| Canonical amendments | 18 | `a6c8ac89154055ff002b9b27e655da1b783a10cbf6ecbd97870b86588ce00d49` |

The [synchronization record](sync-openspec-provenance-2026-12-19.md) records the aggregate requirement counts and the retained predecessor evidence.
