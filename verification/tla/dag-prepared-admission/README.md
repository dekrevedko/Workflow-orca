# Prepared DAG input and admission authority

This bounded safety model follows one mapped target B between scheduler
selection, receipt preparation, turn acquisition, snapshot validation, a frozen
candidate batch and the actual native append. A (ordinal 0) is already admitted.
In the ranked layout its join makes lower-ranked C ready before B. In the
independent layout its join changes V while B remains the lowest ready node.

The three entry paths are distinct. The shipped scheduler observes spare
capacity before mapping/submission and calls the admission mutation directly
with a captured V/fence. Its finally releases that exact turn; a retry needs a
newer grant. A direct internal caller may prepare while full and receive
CapacityDeferred. The separately captured child bridge additionally checks its
local broker entry. Local truth can lag another host's native takeover; the
backend independently checks exact version, fence/purpose and spent/released
authority. Version rejection precedes fence rejection.

Receipts retain issuing coordinator, generation, fixed run/definition binding,
mapped value/fingerprint and deterministic child identity. The candidate freezes
those fields; committed input and actual notice are independent state. Copy and
foreign controls are separate: one presents an unissued object identity, the
other an actually issued nonce held by another coordinator. The replacement
witness requires rejection first, then that recipient's new mint and commit.

## Bounds and assumptions

- Both normal layouts use two issuers, limits 2 and 1, three logical node names
  (C is disabled in the independent layout), at most two B evaluations and two
  attempts per issuer, at most five grants, and one B admission.
- A/C joins, C admission and the barrier are authentic fenced writes that spend
  their turn and advance V. A/C terminal facts are assumed authoritative when
  their abstract join occurs; child-journal validation is outside this module.
- Receipt values are represented by immutable 42/fp42; the binding mutation
  produces a coherent 43/fp43 before framing. No serialization or arbitrary
  user-value behavior is simulated. A notice identifies the same run/node and
  therefore its deterministic child; it does not contain a copied input value.
- A lower takeover limit may be below existing occupancy. Prior admission remains
  held until its authoritative join. Model slots are logical DAG admissions,
  not physical child-body or mapper-thread ownership.
- Native append is atomic over the supplied effects. The producer must include
  the start notice; the backend does not invent one if it is omitted before
  framing. The backend independently rejects stale V/fence and invalid rank/state.
- There is no temporal property, fairness/SLA, arbitrary graph, process crash,
  garbage collection, dispatched-notice pruning or full terminalization claim.
  Deadlock checking is disabled because the finite environment can stop; blocked
  bounded schedules do not establish runtime deadlock freedom.

## Profiles and discriminators

`profiles.json` contains exactly two normal, nine mutation and six witness rows.
Both normal searches must complete with nonzero explored projected states and
zero queue. Every other row must violate exactly its sole configured named
property. The ranked normal includes two actors; no one-host result substitutes
for it.

| Fault | Named check |
| --- | --- |
| Bypass frontend rank deferral | Native current-V/live-fence rank rejection occurred where CapacityDeferred was required before append. The provider rank defense remains enabled. |
| Widen host capacity | Actual occupancy before B exceeds the actual issuing owner's bound. |
| Accept copied / foreign receipt | Two separate environments discriminate unissued copies and globally issued but wrong-owner identities. |
| Ignore same-V native authority | Old pending fence commits after rotation. |
| Omit start before framing | Actual committed B has no matching actual outbox notice. |
| Forget old admission on takeover | A disappears before its authoritative join. |
| Skip native V check | A genuine version conflict is misreported as a fence failure; this is a classification fault, not necessarily an unsafe write. |
| Alter frozen input | Stored coherent input differs from the original issuing receipt's value/binding. |

The scheduler-only witnesses require rescan/discard then a second B mapping after
C admission, or an actual conflict then the same scheduler nonce on a fresh grant.
The direct-only witnesses cover lower-limit deferral followed by A's real release,
same-V fence rejection then recovery, barrier retention, and foreign rejection
followed by the recipient's own later mint. These are reachable schedules, not
universal progress results. An unsafe direct call cannot satisfy the scheduler
witnesses.

## State projection and source correspondence

`VIEW SourceView` keeps every source action's enabling/core-successor input, each
individual safety predicate, and the transitive raw monitor dependencies of the
selected witness. Historical commit-audit numbers do not enable actions: once B
is stored they remain immutable, and their safety truth values are preserved.
Per-attempt buffers are reset only after return and overwritten before their next
use. Irrelevant witness monitors cannot feed source behavior. Astra reviewed
this forward-closure argument. Normal counts are distinct **projected** states.
Supplemental one-host scheduler checks with/without the view retain the same
safety outcome; those executions are not a proof of the projection by themselves.

The native correspondence uses shipped rank-discard/retained-version/retained-
capacity/lower-limit fixtures, raw fenced provider/cancellation certification,
and Hosting receipt/fence tests. Their graphs and assertions are not a one-to-one
refinement of every model state. Mapper count plus stored bytes proves native
reuse without remapping, not nonce introspection. The generic model runner's
source manifest is only a subset; the case packet separately binds the real
runtime/fixture source tree and exact native results.

Run from the repository root using the pinned private Java/TLC artifacts:

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 `
  -ModelDirectory verification/tla/dag-prepared-admission `
  -ModuleName DagPreparedAdmission -TimeoutSeconds 900 -HeapMb 4096
```

Use the actual case receipt for results. Earlier superseded or timed-out draft
searches receive no qualification credit. Final-head hosted execution remains
the area closeout gate.
