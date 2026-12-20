# Independent architecture review, 19 December 2026

Three independent Codex agents reviewed the same proposal against [PR #74 at 4224315b](https://github.com/dekrevedko/Workflow-orca/commit/4224315b418024253e157b9f6c83c9b3030cf331). Each worked read-only without the drafting conversation. Each requested changes on the first pass and approved the revised **design only**. This is a summary of the findings and dispositions.

| Review | Initial finding | Resolution in the reviewed proposal | Second pass |
|---|---|---|---|
| Execution in both engines | A step could exhaust its budget during graceful rollback. Sealing ephemeral producers could strand a workflow deadline. | [Decisions 4, 5 and 7](../design.md#4-management-from-any-host) order accepted cancellation against unelected timeouts, preserve final decisions and transfer deadline responsibility during shutdown. Physical settlement remains separate. | Approved |
| Multiple hosts and persistence | Lost contact could leave a cancellation pending forever. Cold queue promotion lacked authority. TimerId alone could release a newer claim. | [Decisions 3, 4 and 6](../design.md#3-execution-authority-across-hosts) separate activity, grants and exact claims, define ordered locks, and permit reservation without execution. | Approved |
| Contracts and recovery | Different host partitions could split a stream. Revoked workers needed a way to report return. A SQL Server test would wait for cancellation before letting a live body return. | [Provider requirements](../specs/durable-persistence-and-outbox/spec.md) bind one authority per store and stream, with a separate authenticated return receipt. [Verification](../specs/quality-and-verification/spec.md) separates live rollback from delayed submission on both stores. | Approved |

The first review used Git tree `ffb6768900ce2d8fd35e192695fdba49d44e7371`. The second used `0372bab606bacd6d8d66c6ac03200e8d4ae2af30`. The nine reviewed files have change-directory tree `7b895d64f2088512e18ebeeb5183a9a890140576` before adding this artifacts directory. Subsequent bookkeeping preserves the reviewed files.

## Regression checks to carry into implementation

The [PR's issue map](../../../../docs/releases/1.0.0-rc.2/claims/architecture-review.md) records prior repairs. These examples explain what the stronger invariant should prevent from recurring. They do not establish that the reports remain reproducible.

| Reports | Distinguishing observation |
|---|---|
| #88, #93, #97, #99, #100, #103 | Hold a healthy one-attempt body across duplicate wakes. Check one entry, the original outcome and unrelated-key progress. |
| #90, #94, #118, #134 | Observe token delivery, final election, physical return and shutdown separately. Compare a blocked synchronous prefix with a paused remote worker. |
| #96, #98, #117, #133 | Delay retry admission and interrupt a multi-pool grant. Check the deadline origin, retained capacity and exact disposition. |
| #101, #102, #113, #115, #116, #132 | Interrupt rollover, timer handoff or a claimed batch. Check that no old claim can consume the successor's last wake. |

Per-instance ownership alone cannot resolve shared route contention (#84), type identity (#82), lossy serialization (#114) or projection consistency (#129). Retain the dedicated regressions. Keep the original #76–#79 workloads and the full issue suite in [tasks 2.2 and 6.1–6.3](../tasks.md).

## Before implementation

- Task 1.4 must reconcile the [existing expired-attempt rule](../../../specs/durable-runtime/spec.md#requirement-workflow-and-step-deadlines-survive-restart) with accepted cancellation and earlier terminal elections. Record independent approval of the resulting contract before source work.
- Task 4.4 must exercise legacy `ITimerScheduler.ScheduleAsync` in addition to claim, completion and release. The PostgreSQL upsert can currently clear a held claim. Attempt a stale reschedule after another worker takes over.
- Choose measured renewal, activity, polling and takeover bounds and define trusted evidence for protected recovery. Until then, uncertain protected work stays reserved. Neither logical cancellation nor a body return proves an external system stopped.

## Validation scope

The contract reviewer separately approved the [pending record](pending-openspec-provenance-2026-12-19.md) and its two guard metadata updates at tree `2addea7e4c9732a581ce0126fbc871214c43ff92`. Removing this change reproduces all 297 prior records byte for byte. The canonical inventory and assertions are unchanged. The 13 additions and two modifications remain pending under task 1.4.

Strict OpenSpec validation passed the proposal and all 50 change and specification entries on this branch. The five deltas contain 57 scenarios. All 27 tasks remain open.

The targeted Release run of OrcaCore.DeveloperSurface.Guards passed 25 tests with none skipped. It covered 18 OpenSpec corpus tests, five DAG stream identity tests and two task accounting tests. No runtime, database, integration or release qualification run is claimed for this design.
