# R02 queue, resize and debt design

Status: proposed for Astra 6.2 review. Entry local R01 checkpoint e53cb126;
master bc6f142b remains integrated. No new production defect is established.
R01 local evidence and final-area hosted status remain distinct.

## Contract and remaining question

durable-runtime requires the partition-wide eligible FIFO prefix: skip closed
owners, stop at the first live complete request that cannot fit, including when
a younger request needs a disjoint idle pool. Capacity increases reserve the full
prefix in their capacity-change commit, with all selected checkpoints fenced.
Shrink creates debt without revoking any issued reservation. Management operation
IDs bind exact pool/capacity and replay their original result without new writes,
tickets or generations. Creation capacities remain the configuration agreement,
not the current resized values.

R01 covered mixed-pool atomic grants, immediate/queue admission, all-selected
owner fences through release and upsize, and independent governance CAS. Existing
ResourcePoolResize has10 profiles for upsize/FIFO/owner-vs-governance conflicts; its
Reservations property deliberately forbids debt, so it does not qualify shrink.
Compiled Section7GovernanceScenarioHost closed-resize-replay-and-debt and
creation-versus-current-capacity already cover single unscoped-pool debt/replay.
The new rows specifically discriminate mixed-pool ticket/queue retention and
cross-pool historical binding. Original Applied snapshots are asserted for modern
recorded receipts; legacy missing-Snapshot recovery stays R07.
Existing ResizeQueueAsync and ResizeRaceAsync have strong relational assertions
but no equivalent shared-backing InMemory registration. GovernanceRecoveryTests
cover latest-head and legacy operation receipts in-process; R07 owns corruption.

## Runtime target: eight rows per provider,24 total

Use the selected hosting aggregate, authored scoped obligations stopped before
body activation, independent engine actors sharing actual stores, and fresh
management Get/List projections. Put new provider registrations in separate test
classes/files so later cases do not invalidate R01's approved source inventory.
InMemory factories share both real backing stores as R01 does. PostgreSQL uses
real containers; SQL Server remains experimental. No process-death/DB-restart
claim is made.

Requalify four existing schedules on all three providers:

Reuse the existing four native identities in each relational provider; add only
four new names per relational provider and eight InMemory names (16 new names,
24 executed rows total). Do not add duplicate relational wrappers.

1. ResizeQueueAsync: idle disjoint pools, oversized live head, upsize grants both
   head and follower together; exact ticket IDs survive replacement; recorded
   result replays even after the owner is later released.
2. ResizeRace.BlockedHead: partial increase leaves the live head/follower queued;
   release grants the whole head and preserves the younger waiter.
3. ResizeRace.OwnerCancels: detached owner read loses its checkpoint fence.
4. ResizeRace.HolderReleases: release wins governance CAS; recomputation retains
   the already-transferred ticket and gives the follower one fresh generation.

For InMemory, only make legacy provider bootstrap optional when no provider
IHostedService exists; real provider startup remains unchanged. Any helper edit
receives source/evidence review. No product change is planned.

Add four discriminator schedules:

5. **MixedPoolDebtRetainsOriginalTickets.** X2/Y2; scoped H holds X2/Y1, T queues
   for X1/Y1, younger D queues for Y1. Shrink X to1: debt1, available0, both H
   tickets unchanged; no partial T/D grant. Give X/Y distinct review intervals.
   Expire at a controlled time between their original deadlines: mark exactly X,
   retain both immutable ticket identities/units/generations and debt; repeat is
   read-only. Then advance beyond Y deadline, mark exactly Y, repeat read-only.
   Assert per-pool oldest marked deadlines and complete public accounting. Review
   flags may change; immutable ticket tuples and held units must not.
   Restore X to2: debt0 but no free X, so both waiters remain. Release H: T X1/Y1
   and D Y1 promote in one committed full-state record. Check exact released H
   tuples, retained queue IDs before promotion, T/D generations and zero body
   entries throughout the four new rows. Existing ResizeQueueAsync intentionally
   enters one body on adoption, so do not assert zero bodies on all legacy rows.
   Direct release of H at the injected preactivation cut qualifies a real store
   transfer, not workflow-authorized lexical/physical scope exit.
   Workflow quarantine/physical uncertainty is qualified in
   R05; this row covers issued/review-marked tickets and does not relabel those as
   physical quarantine.
6. **OperationBindingAndHistoricalReplay.** Hold a mixed-pool owner. Resize X to3
   with opA; later resize X to1 with opB. Replaying opA returns its original result
   and snapshot while fresh management still reports current1. Reusing opA for
   poolY or capacity4 returns the complete recorded/attempted Conflict identity.
   Assert no new governance version, ticket, generation or body invocation for
   any replay/conflict, through an independent actor.
7. **SkipClosedHeadButBlockLiveHead.** X1/Y1, ordered scoped A(X3),B(X2),C(Y1).
   Close A by committing workflow cancellation and stop before governance cleanup.
   Increase Y to2: skip A, live B still does not fit, C must stay queued despite
   idle Y. Increase X to2: B and C promote in one commit, A's original waiter may
   remain for legitimate recovery. Check the exact FIFO IDs, all selected tuples,
   unrelated reservations and zero protected entries.
8. **ReleaseWinsShrink.** X2/Y2, H X2/Y1 held and T X1/Y1 queued. Prepare X shrink
   to1; before its actual provider append, another actor releases H and promotes
   T. Inspect the stale attempt before retry: Conflict.ActualVersion equals the
   winning head, raw payload/version unchanged, H not resurrected and T's exact
   new tuple retained. Retry shrinks current state to1 without replacing T or
   changing its generation; operation binding remains exact.

Use store decorators covering both AppendAsync and AppendIfCurrentAsync. Never
score a guard-map shape assertion or timeout as a stale-state counterexample.
Give each negative a unique named state-oracle message, exact native identity
and assertion-stack owner. Release gates/finally and wait for admitted work to
settle. Stopping an authored pending occurrence is an injected deterministic cut,
not an OS-crash claim.

## Formal gate

Freshly execute all10 existing ResourcePoolResize profiles with exact native
classification, completed normal queue0 and the actual sole-property temporal
assumption counterexample. OldNeedsRelease uses Fault=noDrain with unchanged
fairness, and demonstrates a historical no-drain stutter; do not label it a
scheduler-fairness-removal proof. Preserve the historical10-profile manifest/evidence
at their original commits.

Proposed minimal extension: add a separate DebtInit/DebtNext/DebtSpec family in
ResourcePoolResize.tla, leaving the existing Init/Next and10 searches unchanged.
Reuse a bounded protocol state only within the new spec: issued mixed request
H, queued T and disjoint follower, current capacity, retained original tickets,
resize-operation binding, detached version/proposal, one release winner and
retry. Shrink/debt and accounting must be distinct from revocation, not obtained
by weakening the old Reservations invariant. A no-op/replayed operation is
read-only; a release and its selected promotions commit together.

Review whether this extension closes an actual ordering gap without unnecessary
model duplication. It must distinguish shrinking a prepared stale snapshot after
a release, debt without loss of the original reservation, clearing debt without
false free units, and idempotent binding. Include a complete safety profile,
reachable debt/release-retry witnesses, and named revocation/stale-CAS/binding
faults if represented. Minimum independent witnesses cover the full debt/restore/
release path, release-wins-reject-retry without resurrection, and historical opA
replay after opB with separate pool-only/capacity-only conflicts. Validate returned
records/results independently of current projection. The legacy temporal parser
must strip comments and accept one declared identifier under PROPERTY or PROPERTIES,
with native13, no invariant violation, lasso/stutter and completed zero queue.
Bound IDs/units and state exactly; do not add an unbounded
progress claim. Extend profiles with an explicit reviewed successor and pin actual
configuration closure; do not alter historical approvals to fit the successor.

The existing ResourcePoolResize capture mapping declares hosting/protocol/relational/
tests but omits the new owning resource-governance.yml workflow and area plan.
Extend the resource-specific closure condition from MultiPoolAdmission to all six
resource modules (ResourcePoolResize, ResourceGrant, GrantWake, LateProtectedStep,
LeaseConfirmationRace, MultiPoolAdmission), preserving the declared resource spec,
mode matrix, area plan and workflow inputs. Review the exact capture successor,
update only the trusted current hash and run authenticated positive/HiddenBudget
negative controls. Preserve immutable R01 and historical capture/evidence records.
Prove actual inclusion in every qualified R02 manifest rather than inferring it.
Do not add unconstrained top-level variables to the old model: use the existing
pool variable as typed DebtSpec state or explicit instance substitution so old
Init/Next searches remain exactly bounded. Record a fresh parent10-profile run
before extension and compare original configuration bytes, classification,
normal state/depth/zero-queue and named negative traces after the extension.

## Controls, freeze and progression

Candidate runtime mutations: discard held tickets on shrink; skip a live nonfit
head; stop at a closed head; ignore recorded operation pool/capacity identity or
append on replay; accept/resequence a stale governing proposal after transfer.
Select only mutations killed by the corresponding real state/binding assertion.
Retain raw binary patch, native reverse0, all16 TRX counters, exact row/message/
stack and positive flanks with byte-exact restoration. Failed builds, wrong-site
assertions and incomplete searches receive no passing credit.

After design approval, implement only missing evidence, review implementation,
commit source, qualify all three providers/formal/source controls on that clean
commit, obtain Astra evidence review, save compact native proof and commit the
case. R08 must rerun final actual-head suites and verify hosted checkout artifacts.
Then progress to R03 automatically, including its separately recorded barrier
metadata discrepancy.
