# Verification plan for DAG history and projection repair

## Existing evidence and its limits

The PostgreSQL 17 experiment on e3cbc598 used a fork, join, approval wait and final node. It stopped the host, emptied the DAG checkpoint payload and removed Durable child projections. The DAG fold used existing records. Reconstructing ordinary workflow state required a separate experimental journal that is excluded here. A new worker resumed the waiting child and duplicate approval was classified as a duplicate. Each of four runs rejected gaps, missing tails and corruption on both histories. Only three of those six injected faults per run exercised the DAG.

| Nodes | Run records | Current read | Full fold | Earlier snapshot plus three records |
|---|---:|---:|---:|---:|
| 5 | 12 | 0.68 ms | 0.83 ms | 0.72 ms |
| 25 | 52 | 0.96 ms | 1.64 ms | 1.00 ms |

Median over 60 rotated reads after five warmups with 12 child steps before the wait. The earlier DAG checkpoint was in memory. No persistent intermediate checkpoints are proposed. The wide run had 37 expected physical entries. The experiment did not qualify recovered node indexes, operational evidence loss, SQL Server, production repair procedures or large histories. These remain explicit acceptance work.

## Required acceptance after adoption

| Case | Fixture and oracle |
|---|---|
| AC-679 | Compare every committed operation prefix including grouped final mutations against the live checkpoint codec and complete node rows. Include null versus absent, typed bindings, failed mapping, dependency blocking, independent children, cancelled child, successful and failed joins, integrity fault, poison reconciliation and terminal closure. Compare provider timestamps at their stored precision. |
| AC-679 | Delete or duplicate a version, truncate a suffix, swap run or operation identity, alter receipt bounds, insert a foreign kind, unsupported format, changed checksum or trailing record, and present a matching checkpoint over damaged history. Require exact rejection without writes. Remove or corrupt the head digest independently of the payload. Refuse repair. |
| AC-680 | In an isolated copy damage checkpoint bytes, node rows or both, keeping the trusted head. Verify a dry run with no mutation. Exercise both repairable mismatches and a healthy no-op. Reject missing identity, changed evidence, live grant, receipt loss, child collision, retained prefix loss, unproven operational evidence and inability to establish quiescence. |
| AC-680 | Crash before write, between payload and node updates, before commit and after commit before reply. Reopen storage and repeat. Compare canonical bytes and all node fields, verify exact old or complete new projections and an unchanged head. Force lock deadline, competing append, lease renewal, observer churn and retention between plan and apply. |
| AC-681 | Resume a cold child wait, a committed start awaiting consumption, an unjoined terminal child, a cancelling run and a terminal run. Replay old operations, try stale fences and race duplicate child delivery. Verify original receipts, no extra dispatch or skipped join and one winning output. Include independent protected settlement and expired observer cases. |

During isolated repair compare before and after inventories of run headers, stream rows, receipts, bindings, leases, request queue, subscriptions, outbox identities and dispositions, child streams, capacity reservations, quarantine and external effect receipts. Compare all fields outside the narrow repair allowlist. Assert zero mapper, handler and business invocations during verification and repair. After reopening, distinguish legitimate previously pending delivery from replay-generated work by identity and physical entry counts.

In the InMemory harness capture the immutable evidence before damage. Verify no mutable object aliasing, refuse a foreign or absent image and race an observer against a failed and a successful swap of the snapshot node collection and checkpoint. Require every other field and retained record to remain equivalent. Verify the ordinary shipping build has no maintenance entry point. Exercise the relational maintenance executable independently of tests. Run native PostgreSQL and SQL Server transactions, independent hosts and restart drills with identical histories. Preserve development and experimental tiers. Measure short, wide, deep and near-limit runs. Demonstrate bounded memory and refusal when transaction limits cannot be met. Verify reads use the current snapshot in normal operation. Record command lines, pinned revisions, provider versions, timings, fault outcomes and operator rollback evidence. No RC endurance claim is included.
