# G04 — prepared mapping between selection and durable admission

Design draft; Astra review and the G03 checkpoint precede implementation.
This case adds a small bounded safety model for the composed scheduler/bridge/
provider interval. It is not a runtime refinement, fairness argument or model of
physical child bodies. Reuse current native fixtures as correspondence evidence.

## Two layouts and actual ownership

In the ranked layout, A (ordinal 0) is already admitted, C (ordinal 1) depends on
A, and B (ordinal 2) is ready. B begins mapping while C is pending. A's authentic
fenced join makes C ready. `DagCoordinator` selects C and discards the higher
prepared B receipt; B needs a later mapping if selected again. Do not incorrectly
claim the ordinary scheduler retains B's receipt across that ordinal change.

In the independent layout, A and B are independent; A's join changes the journal
version while B remains the lowest ready node. The scheduler may retain/retry
B's same host-local prepared receipt across that conflict. Both layouts need
separate reachable witnesses. Host 1 and host 2 have fixed, different node limits;
a lower-limit takeover preserves existing admissions until authoritative joins.
The original coordinator may reuse its receipt with a fresh turn. A different
coordinator must mint its own receipt; a copied serialized value is not the
registered reference identity.

## State and actions

Represent the owning run phase, actual journal version/node states, immutable run
input and dependency identity, committed child/input and actual outbox notices.
Represent a live turn by owner, unique epoch, purpose, and whether it committed.
Record per-host mapper selection/evaluation, minted receipt nonce/issuer/binding,
captured expected version/fence, and a frozen candidate batch. A result trace
records its stage and response, independently of the mutable producer predicate.

Separate selection/map completion, turn grant, front validation, pending native
append and backend application. Competing A joins, C admission and cancellation
are authentic writes under their own live purpose/fence, not arbitrary version
increments. Turn rotation without a journal write isolates a stale-fence cut.
After every actual write, advance V and spend that turn. Bound the model by two
issuers, one A join, one C admission, one target B admission, one barrier, at most
two B mapper evaluations per host and at most five grants. Enable bounds through
the protocol actions, not a search constraint that silently discards bad states.
Use separate configurations if all-layout exploration is needlessly expensive.

## Oracles and layered controls

Derive committed-state properties from the actual pre-append state and actual
records/outbox: accepted B input came from its registered issuer/nonce; the node
was running/ready and eligible; capacity at that admission was below the issuing
host's current limit; expected V and exact fence matched; prior admissions were
not forgotten; and the one input admission has its matching persisted start.
Lower limits may fall below already held admissions; do not assert that the
current occupancy always fits a replacement's smaller ceiling.

The provider independently checks authored rank and state. Bypassing the front
rank check should reach a native protocol rejection instead of the required
`CapacityDeferred` before append. A response/stage oracle must catch that fault;
do not remove both defenses and label it one production fault. Native append
checks V before fence. An old batch after an authentic join may violate both;
the same-V rotation is required to isolate fence rejection. Registered existing
input has its actual replay precedence, even after cancellation; an unregistered
receipt must not become Existing simply because input already exists.

The provider atomically commits supplied outbox effects; it does not invent a
missing child-start notice. Omit the start *before framing* to test an orphaned
admission against the actual outbox. Deleting a notice after hashing is a
different malformed-frame control. Keep the produced input/child and the actual
notice state separate in the model. No success property may infer the notice
from a producer intent variable.

Provisional controls: front rank bypass (wrong response/stage), omitted capacity,
accepted foreign/copied receipt, ignored same-V native fence, and omitted start
before framing. Add a version/result or receipt-retention fault only if a native
assertion distinguishes it. Normal searches must finish nonempty with zero queue;
each mutation violates its sole named property and each witness reaches its
named state. No temporal progress claim is proposed.

Reachability must include rank invalidation/C before B, unchanged-rank same-nonce
version retry, lower-limit withholding followed by real slot release/success,
same-V stale F1/F2, cancellation retaining prior admission, and an independently
minted replacement-host receipt. State exact bounds and assumptions in the model
README and qualify every profile with the pinned toolchain.

## Native correspondence and completion

Use the shipped-host stale authored-rank fixture, retained-receipt version and
capacity certifications, copied-receipt tests, and G03's local/native fence cuts.
Inspect actual compile/discovery and run the exact selected provider names.
Any proposed new runtime fix first needs a reproducible native failure. Review
the model/property controls and runtime correspondence with Astra, qualify their
actual source, then commit before G05. G07/G08 retain maintained exact-head and
hosted qualification gates.
