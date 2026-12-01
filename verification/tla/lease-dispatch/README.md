# LeaseDispatch finite experiment

R05 admission acknowledgement and scoped failure settlement. This is a bounded
causal model with freely interleaved reader, native commit, acknowledgement,
claim, physical entry/return, external stop, workflow result and governance reuse
actions. It is not a runtime refinement or composition with GrantOwnershipProof
or LateProtectedStep. It proves no unbounded retry, global exactly-once or progress.

Two runtime roots contain three potential drivers (a1/a2 share A; b belongs to B).
Each driver makes at most one admission proposal and one recovery read; workflow
versions are bounded at6 and histories to two author entries including the
seeded PostEntry invocation. One operation has two possible immutable coordinates.
The original full group is abstracted as X1.g2 plus Y2.g1 with token A. Concrete
native tests check owner/request/receipt and all ticket facts on each provider.

Initial layouts state the causal precondition they assume: Admission starts
before native admission; LostAck starts from a committed admission without local
proof; PostEntry also seeds one observed original entry and surviving external
job; Failure/Expiry/Confirm seed their stated current ownership. LateAck seeds a
committed-but-unacknowledged pending handle. StaleReader seeds an older retired
handle/reader and a newer acknowledged Ready coordinate, to test local conditional
lifecycle turnover. This latter seed is not a theorem deriving clean retry or
persisted compatibility. Native immediate/backoff/Required-mode and lifecycle
flanks remain necessary. ResultRace supplies detached readers for stale-W controls.

Pending has one reservation owner; Claimed has a separately recorded physical
claimant. Claim and physical entry are separate transitions. An entry-pending private handle
must retain the installed exact claimant/reference; only explicit cancellation,
settled result or observed root/terminal retirement invalidates it. Duplicate
expiry cannot publish failure while a different local pending/claimed owner is
outstanding, including after a remote root has made ownership ambiguous. The
IgnoreLocalClaim negative profile targets that independent provenance oracle.
Its shortest counterexample bypasses Pending ownership before acknowledgement;
AmbiguousClaimedDeadline proves Claimed reachability. A control restricted solely
to Claimed priority still needs its own native targeted failure.
Ready-at-D without any local claim is modeled through an independent-root expiry
path; clean local no-entry expiry remains a native runtime qualification flank. The deadline witness
requires the same claimed handle to remain pending entry while a different local
driver actually defers at D. Pending duplicate witnesses require prepare/defer or
post-native/pre-ack observation before the same winner's clean completion.
LostAck/PostEntry require actual host loss before a fresh recovery read, that reader's native ambiguity CAS, replacement entry
and committed outcome. PendingAbort likewise orders committed acknowledgement
loss/abort before a fresh read, native ambiguity CAS, actual replacement entry and
committed outcome. Normal safety still explores earlier-read interleavings. Drift/stale-reader goals
observe those actions before successful claim; late-ack goals observe retirement
or newer consumption before acknowledgement, not after-the-fact conjunctions.

The single fixture job cannot restart after a stop. Healthy fresh normal work
explicitly drains its own effect on author return. Ambiguous/recovered work has
an independent surviving external actor: body return is not physical stop. The
TrustBodyReturn control lies at that exact confirmation boundary. Wrong token or
partial group are actual evaluated confirmation inputs; the rejection witness
requires wrong-input rejection before correct confirmation and rival progress.

NoResurrection and NewerWitnessPreserved compare actual candidate handle state
against retired references and observed/acknowledged versions. They do not inspect
the fault selector. Entry history, native W CAS, actual external stop and G rival
ownership are independent oracles. Negative profiles isolate one exact named
property; witness profiles have distinct inverse-goal names. Expected native12
counterexamples are positive model-experiment results, not passing implementations.

The profile manifest is the exact finite set. Qualification requires completed
normal search with native0/empty queue, each exact named native12 witness/mutation,
and byte-identical source/configs. Earlier timed-out or semantically deficient
model drafts are development artifacts and earn no qualification credit. The
normal search and all traces require Astra6.2 implementation/evidence review
before the R05 runtime repair. No liveness assumptions are hidden in safety.

The 30 profiles comprise one normal search, twelve fault mutations and seventeen
reachability witnesses. Roles follow the actual Fault/Goal constants: normal uses
None/None, a mutation enables Fault with Goal=None, and a reachability witness uses
Fault=None with a non-None Goal. LeaseDispatchReuseWitness is a fault mutation:
its name describes the reused admission witness, not a reachability experiment.
The qualification preflight checks this correspondence before launching TLC.
