## 0. Process-only successor gate

- [x] 0.1 Prepare the exact four proposed successors, source-pinned process registry, pending provenance, and self-inclusive review packet. This completes preparation only, not approval of a contract or source.
- [x] 0.2 Obtain independent process APPROVE; checkpoint only the frozen target, add the byte-exact verdict in a direct-child evidence commit, then activate by checking this task only. No source or canonical change is authorized.

## 1. Run-persistence/progression contract and atomic canonical transition

- [x] 1.1 After 0.2, freeze the complete run lifecycle and exact signatures/outcomes: typed stream/record identity, public/advanced API changes, actual `IWorkflowEventStore.AppendAsync(ProviderCommitBatch)` ownership, graph/run-input persistence, fenced discovery/recovery/admission, all run failure/cancellation/terminal transitions, notification subscriptions, dedicated child pump, DAG-role-only ready claims, CapacityDeferred, present-null bytes, production schema and certification. Reconcile every document listed in design Decision 7, append dated decisions, refresh Task 7.3/map pins and re-pin revised proposed blocks/artifact while keeping prior history byte-exact. **Prepared, not approved:** `artifacts/task-1-1-run-contract-2026-10-04.md` and `artifacts/task-1-1-exact-api-additions-2026-10-04.md` freeze exact lifecycle/API/schema/certification. Task 1.2 stays unpinned for checkbox-only activation; 1.3–3.2 remain open.
      **RC-1 remediation prepared:** separate `artifacts/task-1-1-run-contract-rc-1-remediation-2026-10-04.md` and exact API/signature successors define bridge-only FIFO lease access, bounded turns, remote join/cancel progress, behavioral scenarios, expired observer cleanup and compact event/checkpoint storage; retain the rejected packet byte-exact. Task 1.2 remains unpinned; no other task closes.
      **RC-2 remediation prepared (2026-10-05):** the new rc-2-remediation contract/API/signatures move all decode/map/normalization outside bounded turns, retain immutable receipts, cap physical evaluations, and define pressure, test time, local FIFO, explicit limit, public cancellation trigger and persisted states. DG-P19–21 are source/provider exits, not current test credit. Both rejected packets remain byte-exact; 1.2 stays unpinned.
      **RC-3 remediation prepared (2026-10-05):** rc-3-remediation contract/API/signatures keep the lease/receipt model, separate isolated run evaluation lanes from the per-run child ceiling, enforce zero look-ahead and fenced authored admission, restore non-success transitive blocking, and define ready wake acknowledgement/discovery. DG-P22–24 are future real-storage exits. Retain all three rejected packets byte-exact; 1.2 remains checkbox-unpinned.
- [x] 1.2 Obtain independent contract APPROVE and record its reviewed tree, unique final verdict, single-parent direct-child evidence commit and verdict addition. Checkbox-only activation must stay green without a source edit.
- [x] 1.3 Atomically sync exactly `durable-persistence-and-outbox` (3) and `durable-runtime` (1) with 1.4 after contract approval; preserve all preambles, order and unrelated blocks. Never hand-edit canonical.
- [x] 1.4 In the same target as 1.3, retain the proposed history, bind the exact approved blocks/evidence, mark only the four hash-matched predecessors superseded, and transition to ApprovedPending. Implement one-active-or-archived resolution and reviewed withdrawal/archival rules. Independently review/checkpoint/evidence the atomic target before source; activate by checking 1.4 only.

## 2. Separately reviewed source/provider slices

- [x] 2.1 Implement the approved stream identity, run protocol, exact provider ports/fences/discovery and atomic aggregate transitions, with API baselines, complete first-create PostgreSQL/SQL Server schemas and real-storage certification; no additional friend or codec permission. [Compiled source closeout and qualification status](artifacts/task-2-1-2-3-source-closeout.md).
- [x] 2.2 Implement dedicated role-independent child pumps and DAG-role-only ready sink/claim partition; prove wrong-lane release and no external acknowledgement, deterministic start/join/cancel recovery and poison rules. [Compiled source closeout and qualification status](artifacts/task-2-1-2-3-source-closeout.md).
- [x] 2.3 Implement the approved Dag.Hosting-to-durable bridge and full run lifecycle: exact declared-output decoding, CapacityDeferred versus AdmissionStopped, current-owner limits after restart, notification-driven joins/cancellation/terminal waits. Include the deferred source-only UnsafeAccessor/expression ban and DagRuntimeView.cs evidence-path audit without claiming they were fixed by this process gate. **RC-3 P3-2 source obligation:** define active/retired evaluation-lane gauges (including cancelled stuck mappers), idle dedicated-worker reuse and lifecycle accounting in this separately reviewed source slice; any API/signature additions need that review, not this transition. [Compiled source closeout and qualification status](artifacts/task-2-1-2-3-source-closeout.md).
- [x] 2.4 Obtain independent implementation approval for each large slice and checkpoint it before the next; refresh only the explicitly reviewed baseline/provenance changes. Reshape 8.4/8.5 may close only on their complete compiled evidence, not this contract checkbox.

## 3. Final evidence and registry closeout

- [ ] 3.1 Freeze complete implementation/acceptance/provider evidence and refresh stale status in a reviewed target, preserving all earlier approved/rejected packets.
- [ ] 3.2 Obtain independent final APPROVE, bind Complete to actual checkpoint/evidence/verdict objects, checkpoint the closeout, add its evidence, then activate this checkbox only. Archive separately if requested.

**Atomic 1.3/1.4 checkpointed:** independent transition APPROVE is bound to checkpoint 1770b2b, evidence 18bf865 and activation 89e3b18. Tasks 1.3/1.4 are complete. The RC-3 packet and dated transition addendum remain byte-exact.

**Task 2.1 first bounded source slice (2026-10-07, pending review):** typed WorkflowStreamId identity and exactly the seven approved OrcaCore API additions; existing workflow-only provider append/tail ports reject DAG/default IDs before storage access. No DAG persistence, run protocol, schema, fencing/discovery, pump, bridge or DG-P certification is claimed. Task 2.1 and 2.2–3.2 remain open; no activation checkbox exists for this partial slice. See artifacts/task-2-1-stream-identity-slice-2026-10-07.md.

**Fingerprint contract refinement proposed (2026-10-14):** the separate addendum, replacement exact API catalog and standalone signatures/rehydration proof refine only the two storage-record fingerprint fields (six proposed API keys). Require independent review, exact checkpoint and direct-child verdict evidence before the next source slice; there is NO activation checkbox for this partial-contract refinement. Task 2.1 and 2.2–3.2 remain open. The next reviewed source target must bind that amendment approval and address the three round-100 findings; none is claimed fixed here. See artifacts/task-2-1-fingerprint-contract-addendum-2026-10-14.md.

**Task 2.1 combined protocol/provider source target prepared (2026-10-29, not independently approved):** implements the approved protocol/fingerprint boundary and the three provider data planes together, plus the explicitly proposed Released lease outcome. Consumes fingerprint approval a6f02fa/3c2cd96; locks activated task 1.4 complete, adds no-effect early-rejection certification, and corrects the stale CLAUDE.md transition status. Includes the approved pressure snapshot/gauges, API candidates, first-create schemas and real-storage tests. No new runtime pump or Hosting bridge is implemented; the existing external pump fails closed on reserved DAG kinds. Task 2.1 and tasks 2.2–3.2 remain unchecked pending their own complete review/evidence; no source checkbox is activated by preparation. See artifacts/task-2-1-protocol-provider-errata-2026-10-29.md and its exact API/signature candidates.

**Task 2.1 protocol/provider checkpoint recorded (2026-11-01):** checkpoint f62b0aafd8beeb69aa28efaba0f25413c4970b3b has the independently approved tree 0e5300632b9804f096ac45d119a602b5b9f5b9c7; its sole direct-child evidence commit 602844547539e0e5908d250c2a0d9560fc4b25dc adds the round-2026-10-29 APPROVE byte-exact and clears the active freeze. No activation or source-task checkbox followed.

**Task 2.2 combined pump/certification target prepared (2026-11-01, pending independent review):** dedicated every-engine-host child pumps, the capable-sink-only ready claim seam, exact deterministic child binding, atomic terminal-join outbox production, fenced joins/cancellation recovery and visible poison handling are prepared together with the three carried provider-certification failures and the CLAUDE.md status correction. The real Dag.Hosting scheduler/ready-sink implementation, continuous run discovery, public DAG execution and full run bridge remain Task 2.3; no no-op ready sink is installed or allowed to acknowledge work. No new friend, public API, canonical sync, source-task completion or checkpoint is claimed. See artifacts/task-2-2-dedicated-pumps-and-certification-2026-11-01.md.

**Task 2.3 implementation clarification (2026-11-13):** design §15 records the
boot-local run-input binding and logical child value keys. Before enabling run
creation, test restart rebinding and reject mismatched installed types or child
role keys. Carry the child-pump starvation fix in the same uncommitted review
target. No task is closed by this note.

**Tasks 2.4/3.1 evidence disposition (2026-11-15, closeout candidate):**
The [source approval and qualification inventory](artifacts/task-2-4-3-1-source-evidence-closeout-2026-11-15.md)
binds the five already-checkpointed slice approvals. Task 2.4 records those approvals;
it does not close Tasks 2.1–2.3 or reshape 8.4/8.5. Task 3.1 remains open for the
unqualified acceptance/provider cases listed there. Task 3.2, registry Complete,
archival, and the public Task 8.6 API are outside this review.
