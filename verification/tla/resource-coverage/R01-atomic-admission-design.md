# R01 atomic multi-pool admission design

Status: proposed; Astra6.2 design gate pending. Source entry a15d38ca with master
ed1caad9 integrated. No production defect is currently established. The first task
is missing correspondence evidence, not changing existing resource policy.

## Authority and discriminators

Owning contracts: durable-runtime lexical occurrence-owned obligations, one
serialized provider aggregate, Atomic request crosses pools, and partition-wide
eligible FIFO. The complete normalized request grants all-or-none. Queued owners
reserve zero. Selected scoped admission/promotion validates every observed owning
checkpoint in the same provider transaction as expected-governance-version append.

Exercise actual selected host DI and shared workflow/governance provider. Do not
replace it with a standalone pool simulator. Production discriminators are
SerializedResourceGovernanceAggregate.AcquireAsync, CanGrant, Grant, Satisfies, TicketsFor,
ReadAdmissionsAsync, AdmissionRead.ForPromotions, PromoteWaiters, TryAppendAsync,
and ICheckpointGuardedResourceGovernanceStore.AppendIfCurrentAsync.

Use an authored AcquireResources occurrence with asymmetric X:1/Y:2 requirements.
Stop at the existing WorkflowPendingObligationCommitted or
GovernanceReservationCommitted barrier as appropriate. The latter is after the
actual AcquireAsync success and before workflow acquisition publication; replay
at this cut must preserve both workflow and governance versions and zero body entry. Record exact instance/generation/fiber/scope/token and both ticket
tuples. Use independent service providers on the same provider store for competing
reads and writes. For InMemory, resolve both actual backing stores from one
provider-only root and inject those same workflow/guarded-governance instances
into separate engine actors; constructing two default provider roots creates
separate silos and cannot qualify a race or independent observation. Reuse existing friend certification gates and delegating store/
DagEventStoreProbe seams; add no production-only observer.

## Deterministic runtime schedules

Initial target: eight explicit schedules on InMemory, PostgreSQL and experimental
SQL Server (24 runtime rows). Final exact names/counts are frozen after discovery;
no count is passing credit until execution.

1. **GrantAndReplay:** all requirements fit; one governance commit produces the
   complete distinct ticket set. Replay while the same pending occurrence remains
   eligible preserves IDs/units/generations and performs no new logical append.
   Do not assume a post-activation acquire has the same admissibility rule.
2. **QueueNoPartialAndPromote:** X fits but second pool Y does not. One committed
   waiter holds the entire request; no ticket/unit is reserved for that owner in
   either pool. A younger individually fitting request stays behind the live head.
   Free Y, then observe complete promotion and exact conservation in one commit.
3. **OwnerChangesBeforeGrant:** hold after the real detached owner observation,
   publish cancellation/termination from another actor without governance cleanup,
   then resume the otherwise grantable write. Its stale proposal changes no
   governance state and reserves/queues zero for the closed occurrence.
4. **OwnerChangesBeforeQueue:** same cut with insufficient capacity, proving the
   queued append is fenced too. Inspect a fresh provider head/record before retry.
5. **BatchAllOwnersLive:** pool X:2/Y:2, older scoped H needs X:1/Y:2, younger scoped
   T needs X:1. An unscoped Y blocker initially prevents the head. Release makes
   both complete requests fit; one transition grants both with exact original
   occurrence identities and all per-pool ticket generations.
6. **BatchSecondOwnerChanges-Release:** prepare that two-owner promotion and hold
   after both workflow reads. Close only T without changing governance version.
   The first owner remains live/current. The stale provider append must fail with
   the previous governance version/record unchanged. A fresh retry grants H's
   complete request once, never T; the closed waiter may await legitimate cleanup.
7. **BatchSecondOwnerChanges-Resize:** equivalent selected-two-owner checkpoint
   fence through upsize (initial X:2/Y:1, H X:1/Y:2 then T X:1, raise Y to2), with initial capacities/queues chosen to admit both only
   after the proposed increase. Preserve the distinct resize operation identity.
8. **GovernanceConflictAndRetry:** while owner stays eligible, an independent valid
   governance write wins after preparation. The stale append changes no stream;
   fresh retry preserves that winner and creates no duplicate debit/partial grant.

The observer around the provider append must cover guarded and unguarded routes,
so a missing fence fails a state/ticket assertion instead of hanging because the
test only intercepted one method. Observe each committed head/record/version and
fresh management projection. Check zero forbidden physical body entries, exact
queue order and ticket cardinality/tuple; retain preexisting owners/reservations.
Use an after-attempt gate to inspect rejected proposals before the aggregate can
retry. Application checkpoints and governance versions remain separately asserted.

Release all gates in finally, drain admitted work, and await settlement. Timeouts
are failure bounds. These are real provider transactions with multiple actors in
one test process; no OS process kill or database restart is claimed by R01.

## Independent formal target

Add a minimal finite R01 admission model only for the remaining ordering question.
Two pools, at least one owner with positive units in both, two independently
versioned scoped owners, a blocker and one bounded unrelated governance write.
Separate detached workflow reads, proposal construction, owner closure/checkpoint
advance, governance CAS, provider atomic commit/conflict and fresh retry.

Represent actual per-owner/per-pool reserved units and ticket identities as mutable
state, independently of any granted/selected flag. WholeRequestOrNone must compare
those values to the normalized requirements; it must not be true by construction.
Track both selected owner versions separately so dropping only T's condition can
produce an unsafe committed grant while H's condition still holds. Retain a
partition-wide ordered queue, live-head blocking, exact replay and monotone per-pool
ticket generations. Assert owner eligibility at the actual granting commit, not
indefinitely afterward: closing an owner after a legitimate grant must retain its
tickets until valid cleanup. Include a grant-then-close witness to challenge that
nonvacuity and record the committed owner-version observations independently. Do not model shrink/debt or ongoing arrivals in R01.

Check safety without fairness. Reachable witnesses must show actual two-pool grant,
second-pool shortage with zero partial reservation and blocked tail, two-owner
batch, second-owner stale rejection then fresh surviving-head grant, governance
conflict/retry and exact replay. Named mutations must independently expose partial
capacity/first-ticket publication, omitted immediate/queued owner fence, omitted
second promotion fence, stale governance commit and replay debit. The model may
be safety-only; any added progress claim needs a stated finite external assumption,
normal positive control and a genuine sole-temporal assumption-removal trace.

## Source-capture gate

The new MultiPoolAdmission module must declare the actual hosting aggregate,
Runtime.Protocol, both relational providers, provider/Hosting tests and owning
resource contracts in the low-level source closure. Extend the module-specific
capture mapping explicitly; do not reuse another module name to inherit its
fingerprint. Review the exact capture-region change and successor hash, preserve
historical approvals and verify both positive authentication and hidden-budget
rejection. Any changed shared qualification self-test and affected suites must
pass before source freeze. Evidence archives intentionally excluded by the
maintained runner remain excluded and disclosed; no all-path identity is claimed.

## Source-removal controls and acceptance

Controls must reach meaningful named ownership/accounting failures, not merely
mirror the current guard-map construction. Candidates: check only the first pool;
persist only the first required ticket; route scoped admission through unguarded
AppendAsync (separate grant/queue selections); retain only the first selected
owner's checkpoint; accept a stale governance proposal; append/debit on replay.
Bind each control to the exact native row, assertion/stack owner and expected
failure, with adjacent positives where appropriate. Raw nonempty binary patches,
native reverse-check0, exact byte restoration and positive flanks are mandatory.

After approved design: freeze exact schedules/source names, implement test/model
coverage, run baseline. Repair production only if a deterministic failure proves
an existing-contract violation, then re-review that repair before qualification.
Run all three providers, normal/witness/mutation model profiles and source controls
on a clean source target; run affected regressions and exact package guards if
product/API/package sources change. Obtain Astra implementation/evidence review,
retain compact native evidence, commit R01, then advance to R02 automatically.
