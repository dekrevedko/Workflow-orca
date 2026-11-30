# Grant ownership causal-cut experiment (R03)

This module asks a narrower question than the thirteen unchanged `ResourceGrant`
profiles: whether reported/adopted reservation and confirmation facts name their
actual causal commits, and whether a detached ownership confirmation can survive
a workflow-only closure, governance-only ticket replacement, or competing confirmer.
It does not duplicate FIFO/capacity exploration from R01/R02.

The model is a finite set of representative schedules, not a refinement, exhaustive
production protocol, progress proof or arbitrary-interleaving search. There is one
fixed occurrence/owner, two actor labels with fixed winner/loser schedules, independent W/G counters, two
unequal tickets (`X×1/gen2/id17`, `Y×2/gen4/id29`) and one Y replacement. The normal
initial set has seven layout labels: direct, promoted claimants, concurrent
confirmation, workflow closure, Y replacement after/before proposal preparation,
and existing-receipt replay. Replay interference chooses W-only or G-only damage.
Seeded Held/confirmed layouts are explicitly legal prior-state assumptions, not
claims that their prefixes were freshly reached. There is no fairness assumption,
state constraint, liveness, physical-return model, queue, provider implementation,
authorship/occurrence materialization, JSON compatibility or OS-death proof here.

The stage bound is 0–22; W is 3–12, G is 7–17, at most two actual confirmation
writes, seven reports, two returns and two body entries (the second write/early
body are deliberate fault controls). Termination is by forward finite stages and
one successful grant retry, with terminal stuttering and deadlock checking disabled.
The approved development search has 73 distinct states, depth24, queue0. This small
search demonstrates the specified schedules, not broad state-space coverage.

| Model transition/evidence | Source correspondence / independent runtime oracle |
|---|---|
| Separate sampled G, intervening G, successful pending W/B1 | Driver pending append; actual partition/version read before its W attempt. Native cut reads the real W/G stores. |
| Detached winning grant result and direct B2 | Shared `AcquireCoreAsync` returns its winning semantic proof; processor checks complete owner before reporting. |
| Promoter B2 at winning G, later cold-adopter B2 after mark | Immutable host promotion gate after release/resize/STOP CAS; original proof retained across fresh host/benign drift. |
| Two acquisition-journal claims and a separate activation W loser | Provider certification inspects real failed W CAS, zero losing B3/B4 and retained winning tuples. |
| Both prepared B4 actors through `FreshAllowed`/`FreshConfirmation` | Existing checkpoint-guarded G append; one winner, stale G loser, coherent idempotent replay. |
| Captured first read then W/G comparisons on replay | `ConfirmOwnershipAsync` G1/W1/G2/W2 bracket; original receipt remains separate from current mark/version. |
| Oracle from actual storage pre-state/post-version | `o` records original grant, actual activation winner and actual first confirmation independently of detached report/candidate builders. Native tests separately inspect real records, journals and DB body counters. |

Twenty profiles are fixed in `profiles.json`: one normal search, thirteen isolated
source-shaped fault switches and six reachable witnesses. Mutations require native12
and exactly their configured invariant; witnesses deliberately violate their named
negative reachability predicate. Healthy normal safety includes `CausalFacts` over
all four cuts. Invariant/temporal distinctions and complete zero-queue normal
searches are checked by `Invoke-ResourceOwnershipQualification.ps1`; an expected
violation alone is not a proof of implementation correspondence.

Immutable fact constructor/with/JSON value semantics, exact occurrence fields,
legacy/private writers, three provider families and eight genuine process deaths
belong to runtime qualification. Receipt freshness is logical ownership and never
establishes protected physical work stopped. Later closure after a coherent read
does not retroactively invalidate that read; existing step admission/physical
fencing remains a separate contract and verification area seam.
