# Provider-fault and deployment verification plan

Resumable branch: `codex/provider-fault-deployment-coverage`.
Worktree: `C:/codex_scratch/Workflow-orca/provider-fault-deployment`. Entry master/source:
`3980eaf793716f92a956f9c1651d0cd71dc4200f` (2026-12-06 local date).
The owner authorizes automatic sequential completion with saved case records,
periodic master synchronization and Astra 6.3 reviews. The owner changed the
review model from Astra 6.2 to Astra 6.3 on 2026-12-11; historical reviews retain
their actual model attribution.

All four areas of the preceding 36-case E/D/R/G roadmap were on master by
PR #62; its post-merge source
`217e3651` passed 15 workflows/88 jobs. The separately opened progress-record
PR #64 retains that historical boundary. Entry master also includes PR #63's
bounded lease-promotion hint queue and sweep recovery; this area must qualify
its current behavior rather than treating old DAG/resource results as new runs.

Current status: P00–P07 are implemented and reviewed within their named qualification boundaries. P06 fresh-store cutover passed hosted run 48932758879 at 82262ecc; its current-package continuation-binding companion passed both local native schedules and 14 artifact controls. P06 binding also passed hosted run 48934884923 at 381b7dca. P07 passed its prepared local recovery schedule; final-source/hosted P08 remains open. P04 includes an internal SQL transaction cleanup failure-precedence fix; this campaign is not verification-only. Astra reviews in this authoring session are technical gates, not outside-author approval.

Historical qualification sequence follows.

Status: P00–P04 are locally complete and reviewed. P01 at a1ddb9d3 has
90 green hosted checks and inspected clean artifacts. All five P01/P02 jobs
at d4aeb239 passed actual hosted qualification and artifact review; see the
P02-hosted-d4aeb239.json receipt. P03 passed five native schedules, two digest comparator controls and eleven inherited regressions at prepared manifest fac2e13a; its three clean hosted jobs/artifacts passed at 8b6f7aaf. P04 passed both retained-volume database-crash schedules, four native stale-attempt comparator removals with eight passing flanks, 84 artifact rejections/restored positives and 14 inherited regressions at prepared manifest 8b3ff920. See P04-review-and-evidence.json; committed hosted qualification remains P08.
The broader P03 run exposed an unsupported one-physical-Init assertion. The tests-only follow-up at 56c20951 qualifies two controlled precommit evaluations and no postcommit re-invocation; its original red and five native passes are saved in P03-init-speculation-follow-up.json. The three P03 hosted jobs and inspected artifacts now pass at that head, including 56 named artifact rejections and restored positives. General CI passes on an integrated checkout with the identical tree (690 executed provider/integration passes and six unexecuted rows); the refreshed head has 96 successful checks. See P03-hosted-56c20951.json. The historical 8b general-CI failure remains a separate record.
Final campaign-source qualification remains P08. This earlier inventory preceded
the SQL write-lifetime runtime correction recorded by the P04 follow-up.
Resumed 2026-12-10 after scratch consolidation. Master `3e86f3ea` and the
parallel P04 Linux refinement `781e98eb` are integrated at `9687df8d`.
The latter has 99 successful hosted checks, including all P04 native and
attempt-control jobs. Astra inspected the raw records and reproduced artifact
checker false acceptances (swapped SQL transport roles, altered PostgreSQL
severity/inner chains). The narrow classifier/checker follow-up passed both native controllers, four
real comparator removals with eight passing flanks, 106 artifact rejections and
two restored positives at prepared full-source manifest `01a9a886`. Astra reviewed
implementation, exact source restoration and all fourteen native TRXs. See
`P04-linux-refinement-review-and-evidence.json`. The local rows observed IO and
nonzero SQL failures; fresh clean hosted Linux server/zero branches and final
P08 source qualification remain required. P05's three
unqualified development files are preserved outside compilation while this
coherent P04 follow-up is reviewed and qualified. The primary checkout's fifteen
unrelated changes remain intact.

On 2026-12-11, Astra 6.3 approved the durability/writer-diagnostic follow-up at
full prepared source `4b544644`: ten native positives, four named source mutants,
five lifetime rows, and 155 artifact rejections with three restored positives.
All SQL paths require a joined writer and clean final disposal receipt. The
PostgreSQL profile measures durable settings in the actual staged writer.
The historical SQL disposal NRE and exact old PG frame-loss cause remain
unresolved. See `P04-durability-writer-review-and-evidence.json`; publication
census/evidence metadata and clean committed Linux execution are separate gates.

The new master includes the PostgreSQL V1 pilot from PR #66. Prospective Astra
review identifies reusable old/current package and restore machinery for P06/P07;
neither case earns execution credit from that inventory. Current packages,
pre-provider full native restore equality and original capacity-one obligations
remain required by the designs.

The ordering below is bounded and may be refined by the inventory/reviews.

## Area boundaries

Cover provider effects before commit, uncertain caller outcomes after native
commit, initialization/readiness, database-engine outages, host replacement,
loss/staleness of local deployment hints, concrete compatibility cutovers and
a PostgreSQL backup/restore rehearsal with logically admitted work.

Use InMemory as a contract/control implementation when useful; it does not
establish relational transaction, database outage or deployment behavior.
PostgreSQL is the production target and SQL Server remains experimental.
Use only disposable owned test databases, containers and application processes.
This authorization does not deploy production services, publish a release, claim
EKS acceptance, set an RPO/RTO, or implement a historical CreatedAt bulk backfill.
Sustained load/performance and an unbounded production refinement proof remain
separate campaigns.

## Required distinctions

- A stale expected-version rejection is not an interrupted database transaction.
- Killing an application worker is not restarting a database engine. Same-volume
  database restart is not backup/restore to an independent database.
- Throwing after an actual native commit proves a lost provider response at that
  API boundary; it is not automatically a packet-level COMMIT-ack fault.
- A naked ProviderCommitBatch has optimistic version control, not a generic
  exactly-once command identity. Reconciliation must use actual start-key or
  normalized EventId bindings and exact persisted intent/facts. Equal versions
  or a version conflict alone cannot identify the caller's successful intent.
- No-sweep delivery does not prove queue saturation or loss of all local hints.
- Old-reader DTO compatibility does not establish arbitrary mixed-writer fleet
  support. Preserve the documented drain-old-writers deployment boundary.
- A first-start race is a hypothesis. Do not impose both hosts winning their first
  startup call unless a requirement establishes that behavior. Verify integrity,
  fail-closed readiness and a supported retry separately.

## Sequential cases

| Case | Boundary and evidence gate | State |
| --- | --- | --- |
| P00 — current inventory | Map requirements, actual provider/hosting paths, compiled and excluded tests, current model roles and installed/deployment evidence. Review P01/P02 designs and this case order. | Complete; P00-review.json. |
| P01 — definitely aborted native transition | Stage a real transition in each independent workflow, DAG and governance commit domain on both relational providers. Interrupt the identified native session before COMMIT and prove no partial committed frame. Retry the same intended transition and observe its complete result once. Distinguish logical/hook refusal from native interruption; do not impose atomicity between separate port commits. | Complete at a1ddb9d3; P01 prepared and hosted receipts. Final campaign source remains P08. |
| P02 — committed outcome with lost response | Match outward caller failure after a native winning commit and after no commit; use fresh ownership and actual StartIdempotencyKey/normalized EventId reconciliation. Include changed intent and a competing binding at equal observed version. Reuse adequate handoff tests with new actual source qualification. | Complete locally and at hosted d4aeb239; P02 prepared/hosted receipts. Final campaign source remains P08. |
| P03 — initialization and readiness | Exercise fresh competing roots, failed catalog/migration preflight and altered migration digest. Verify complete migration journal/checksums, no business dispatch before readiness, visible failure and cold retry. Any PostgreSQL first-create race must be reproduced before classification. | Complete locally and at hosted 8b6f7aaf; P03 prepared/hosted receipts. Final campaign source remains P08. |
| P04 — database outage and retained-state restart | Identify the actual database lifetime and native writer/transaction, stop and restart the owned engine on the same retained data, and prove changed boot identity plus the original durable-store marker before cold recovery. Compare full persisted authority and separate app-worker death. Connectivity disruption is an optional distinct cut and cannot substitute for engine restart. | Complete locally and on clean committed source 9607e041: both native jobs and restart controls passed hosted run 48928125596 with Astra 6.3 artifact review. [P04 follow-up](../../verification/tla/provider-fault-coverage/P04-sql-write-lifetime-qualification.json) records the internal failure-precedence change. P08 retains final campaign qualification. |
| P05 — deployment hint loss and current authority | Include PR #63: lose all promoting-host hints after durable promotion, exercise duplicate/stale hints and hint/sweep competition, and revalidate current owner/wait/generation after cancellation or reacquisition. Prove exact ticket and single permitted activation/body entry; retain the normal no-pressure path. | All four refinements implemented and reviewed at prepared source 78f68c06. Both providers completed the selection: 29 combined positive rows and eight named control failures, with passing restored flanks and exact raw authority/body/outbox evidence. [P05 refinement receipt](../../verification/tla/provider-fault-coverage/P05-refinement-qualification.json). Final committed-source hosted qualification remains P08. |
| P06 — named compatibility cutover | Use identified old/new binaries, packages and definitions for the supported drain/cold-cutover policy. Verify incompatible bindings fail before instructions and cannot mutate committed state. Scope every old-reader/writer claim to its exact format/loaded binary. | [Fresh-schema policy selected](../v1-acceptance-checklist.md#initial-postgresql-cutover-policy). Executed and independently repeated with published preview.4 and private candidate 1.0.0-rc.p06 from 2bb5e46c on isolated PostgreSQL stores. Native role fencing, incompatible bindings, pre-admission rollback and drained same-version restore passed. [P06 receipt](../../verification/tla/provider-fault-coverage/P06-qualification.json); the exact 82262ecc hosted cutover passed. The [binding-park companion](../../verification/tla/provider-fault-coverage/P06-binding-park-qualification.json) passed on freshly built 82262ecc packages: two native schedules, ten joined public-package role processes, 14 named artifact controls, and verified owned cleanup. Its new hosted job remains a P08 gate. P07 covers admitted work and P08 retains final campaign qualification. |
| P07 — installed deployment and restore rehearsal | Reuse the installed PostgreSQL two-host pilot where adequate. Add a bounded DB-consistent backup with logically admitted held/queued work, stop writers and restore into an independent empty owned database. Before driving a new packaged host, verify target identity and original persisted versions/IDs/obligations; then settle eligible work without inventing release/stop evidence. Separate quarantine claims if actually exercised. | The original prepared schedule is historical. Hosted d02a38f0 failed settlement with two simultaneous target workers; the [live-worker boundary](../../verification/tla/provider-fault-coverage/P07-live-worker-boundary.json) remains unqualified without an inferred exactly-once defect. The reviewed [fenced sequential handover](../../verification/tla/provider-fault-coverage/P07-handover-qualification.json) passed on d02 products with the amended prepared harness: all 30 pre-provider relations, four physical proofs, 11 joined roles, 20 named controls, actual worker stop/join and role/session fence, credential rotation and unchanged held authority before worker 2. Two passive future scheduler rows remain explicit. Final committed-source hosted execution remains P08. |
| P08 — current-head qualification and closeout | Freeze the exact native selection/compiled ownership, model reuse or justified additions, source/command/exit records and meaningful controls. Run affected/full gates and applicable actual final-head hosted matrix, inspect artifacts with Astra and publish a read-only attestation outside its own source commit. | The [final-source protocol](../../verification/tla/provider-fault-coverage/P08-closeout.md) is saved. A [harness volume-cleanup follow-up](../../verification/tla/provider-fault-coverage/P08-volume-cleanup-follow-up.json) supersedes the first 4d85e9df qualification boundary; fresh P06/P07 runs verified removal of all three owned volumes. Completion is recorded by the read-only exact-head attestation at `.codex-run/provider-fault/P08/final-attestation.json` and on draft PR #65 after all required local/hosted/formal gates and Astra 6.3 artifact review pass. An absent or pending attestation means this final gate remains open. |

## Design, review and implementation method

Use canonical `durable-persistence-and-outbox`, `durable-runtime`, provider-role,
resource-governance and hosting requirements. The v1 acceptance checklist names
backup/restore with admitted work separately from the existing worker-loss pilot.
Record an actual requirement anchor and observable outcome for each new row.
An established contract is not weakened to accept an implementation.

For each case: inventory/question → exact Astra design review → compiled native
baseline and meaningful failing control or deterministic product regression →
minimal implementation if a defect is established → affected evidence review →
focused commit. Commit each coherent reviewed phase before advancing. No new
business requirement, public API or storage format is inferred from this plan;
an actual semantic change needs its own explicit design/spec gate.

Prefer fresh executions of adequate existing cases to duplicate tests. Inspect
MSBuild Compile items and actual discovery. The old integration test named
`INT_EP_002_CrashBeforeCommit_RollsBackAppend` is compile-excluded at entry.
An inherited test submitting stale W is an early-conflict control, not P01 credit.

Challenge independent oracles with narrow mutations/faults and restored positives.
Verify native process/session identity, actual cut reached, complete intended
write frame, original IDs/versions, forbidden side effects and cold observer
readbacks. Clean up all owned barriers/children in finally and observe termination.
Timeouts, empty/skipped selections, compile errors, wrong exception/violation or
an unjoined native child earn no passing credit. Capture all sixteen TRX counters.
Polling guards use an explicit TimeProvider and bound waits for diagnosis only.

Existing GrantWake, ContinuationLease, DagChildJoin and GrantOwnershipProof
families cover related authority schedules. They do not prove SQL COMMIT or a
network protocol. Add a new finite model only for a distinct ordering question
introduced/exposed here. A new intent/status protocol, if needed, must distinguish
no commit, this caller's commit and a competitor's commit under identical caller
observations. Reuse requires exact source/config/role qualification; require
completed nonempty zero-queue normal searches and the sole registered violation
for mutations/witnesses. State finite bounds, fairness and external assumptions.

## Master synchronization and preservation

Fetch master at entry, before design/evidence reviews and coherent commits, and
at least every thirty minutes during work. Record SHA/time and inspect incoming
provider, hosting, contract, test, runner and CI changes. Integrate at coherent
checkpoints, preserve both sides and repeat affected review/qualification.

Preserve the primary X: checkout's fifteen unrelated edits, other worktrees and
all earlier E/D/R/G records. Save new outputs on C:. Run builds serially in this
worktree; isolate mutation/process candidates so they cannot change another
running qualification's inputs. Stage only reviewed owned files.

New compact records belong under `verification/tla/provider-fault-coverage/`;
raw logs, source indices and artifacts belong under ignored
`.codex-run/provider-fault/`. Reviews are commissioned same-authoring-session
Astra 6.3 technical reviews, not outside-author acceptance. Final completion
requires the actual final source's hosted matrix and inspected artifacts; keep
its final read-only attestation outside its own commit to avoid self-reference.
Opening/pushing this campaign's PR is authorized; merging it is a separate action.

## Resume

Inspect this plan, the P00 inventory/design/review, current branch/master and the
last case's executed-source receipt. Do not credit a pending row merely because
its plan exists. Continue to the next reviewed case automatically while preserving
all stated scope and evidence distinctions.
