# P00 current-source inventory

Entry source: `3980eaf793716f92a956f9c1651d0cd71dc4200f`. Its actual master checks
API reported all 88 checks completed successfully at entry. This is inherited
hosted evidence, not a fresh local native fault execution. The saved area plan
is `docs/implementation/tla-provider-fault-deployment-plan-2026-12-06.md`.

## Requirement and boundary map

| Boundary | Owning contract/source | Current evidence and next decision |
| --- | --- | --- |
| Complete transition or none | `openspec/specs/durable-persistence-and-outbox/spec.md`, atomic transition requirements; PG `PostgreSqlWorkflowStore.AppendAsync`; SQL `SqlServerStateDocumentStore.ExecuteAsync` | PG stages event/checkpoint/inbox/start/outbox/projection/timer writes, invokes an existing precommit hook, then commits. SQL captures the complete workflow state document and saves it inside a serializable transaction. Native late refusal/disconnect coverage needs P01; stale expected-W rejection alone is insufficient. |
| Lost successful reply | `openspec/specs/durable-runtime/spec.md`, global start-key and normalized EventId requirements | Existing `DurableHandoffCertification` includes real storage plus an injected response failure after match commit. Use it for that precise boundary. Reconcile exact bindings and bytes from a new owner; an expected-version conflict cannot by itself identify whose intent won. |
| Initialization and readiness | `durable-persistence-and-outbox`, greenfield provider initialization/checksum rules; hosting startup and definition preflight | PG reads its journal before per-migration transactions; no cross-root migration lock is visible. SQL acquires a transaction-owned migration application lock. A concurrent PG startup race is a hypothesis; require a controlled baseline and distinguish safe retry from corrupted/partial readiness. |
| Database outage vs worker loss | Provider-native operations and durable ownership/continuation requirements | Existing SQL/PG process controllers and lease-confirmation application-worker death/live-overlap against retained relational storage supply targeted actual cuts. A same-volume engine restart, an app worker kill and an independent restored database are different claims. A workflow/job name containing database-restart is not engine-restart evidence. P04 must observe changed engine boot identity and the same durable-store marker. |
| Local hint loss after promotion | PR #63 `ScopedReservationPromotionQueue`, continuation pump and `DurableScopedReservationRecovery` | Current 256-entry single-reader DropWrite channel is an optimization after durable promotion. The sweep is the recovery path. Existing no-sweep positives are not saturation tests; observe a committed reservation and lose all old hints before cold recovery. |
| Old/new deployment policy | Existing R03 prerelease material and durable definition/plan-binding requirements | Old writers are drained for supported cutover. Neither old DTO-reader proof nor same-process roots certify arbitrary mixed writers. Cold compatible hosts and incompatible definitions must be observed separately. |
| Backup/restore with admitted work | `docs/v1-acceptance-checklist.md` explicitly separates the completed worker-loss pilot from open restore acceptance | Existing preview/candidate pilot has real installed PG worker loss/overlap and documented handoff timings. Reuse it. P07 adds a bounded DB-consistent restore drill on disposable independent storage; no production acceptance/RPO/RTO follows. |

## Existing execution credit to preserve

- E/D/R/G cases keep their original source and bounds. PR #62's post-merge
  217e3651 15-workflow/88-job gate is historical. Entry 3980eaf7 adds PR #63's
  promotion queue/revalidation/pump behavior and its own green master checks.
- `EventStoreCertificationTests.CommitFailure_BeforeApply_LeavesWaitAndInboxEventAvailable`
  and `OutboxRecords_AreNotVisibleWhenCommitFails` submit stale expected versions.
  They remain useful early-conflict controls, not a staged transaction rollback.
- `PostgreSqlEventStoreTests.PostgreSql_CrashRestoresCommittedStateOnly` submits
  a stale W against a live store. Its name does not supply a database crash cut.
- `INT_EP_002_CrashBeforeCommit_RollsBackAppend` is explicitly Compile Remove
  in the integration project and receives no new passing credit.
- The installed preview.4/candidate lease-handoff pilot records seven distinct
  package/run workloads, including sweep-disabled behavior. It is not a hint
  saturation, database restore or unsupported mixed-version fleet experiment.

P00's fresh compile/discovery receipt is a separate artifact. A source audit or
historical master check does not manufacture local process/session/SQL evidence.

## Native fault mechanisms for design review

1. **PG staged cut:** use the existing internal before-commit hook with one tagged
   writer connection/application identity. Observe its real backend/session and
   transaction independently. Distinguish an intentional hook refusal from
   terminating that native backend while its staged transaction is still live.
2. **SQL staged cut:** a fixture-owned AFTER INSERT/UPDATE trigger on the workflow
   state document can block on a controller-owned database lock. Before terminating
   the writer, prove the unique writer session, native waiter/blocker and active
   transaction. A trigger-only refusal is a separate deterministic control.
3. **Cold oracle:** use a new independent connection/provider root to compare every
   effect the actual batch intended: W/head and exact journal facts, checkpoint,
   global start/EventId binding, inbox/route, outbox, projection and timers. Preserve
   an existing unrelated committed frame. Retry with the same intended identities
   only after the abort is established; observe the complete result once.
4. **Uncertain response:** injecting the same IOException before a provider call
   and after its actual native success is an API-boundary indistinguishability
   test. Do not label its first arm an in-transaction DB fault or its second arm
   a physical wire-level COMMIT acknowledgement loss.

P01 covers six native session-interruption rows: two providers times independent
workflow, DAG and governance write paths. SQL DAG also writes relational DAG rows
and its workflow outbox document inside that transaction; it is not merely a
single-document case. For DAG, acquire the real fence before the baseline and
control the existing transaction clock so the five-second maximum lease cannot
turn a blocked writer into a stale-fence rejection. Governance uses a nonempty
two-record batch with a matching observed workflow-version guard and preserves
that workflow version; this is not a claim of a separate workflow write.

The existing DAG `DagFirstUsableWake_CollidingCandidateRollsBack` true arm is
additional genuine late logical rollback evidence: DAG state was staged before
an existing notice identity refused insertion. The false arm rejects earlier.
Neither is a native session failure; neither replaces P01's complete-frame cut.
Database sequence/identity allocators may advance on rollback; their values are
not committed workflow/governance/DAG side effects and are excluded from equality.

No new production hooks, public API or schema format are authorized by these
mechanisms. If an existing cut cannot establish the needed boundary, review the
smallest fixture-only mechanism and its observation before adding a product seam.

## Models

Source review distinguished 29 live profile registries from archived copies.
Relevant reusable families include GrantWake, ContinuationLease, DagChildJoin and
GrantOwnershipProof. They model authority/notification/claim or lost-ack schedules;
they do not refine SQL COMMIT or a network protocol. No new model is justified
solely by asserting database atomicity or normalized equality.

If a repair introduces a new independently mutable intent/status protocol,
review a small caller-knowledge/provider-state model first. It must distinguish
no commit, this intent and a competing intent under the same caller observation,
include cold observers, and kill a version-only recognizer. Current inventory
establishes no such new protocol or production defect.

## Review and next step

Commissioned Astra 6.2 formal/provider peers supplied the source audit and bounded
case recommendations. The exact saved plan, native batch/oracle design and fresh
discovery still require their case gate. Reviews are same-session technical peer
reviews. Execute P01 and P02 after their exact design is approved, retaining
actual cut identity and the native result independently from expected outcomes.
