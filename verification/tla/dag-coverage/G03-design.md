# G03 — captured admission authority on relational storage

Design gate only. Prerequisite: reviewed G02 case checkpoint. Base implementation
is the G01 runtime at `483f10b0`, integrated with master `b505c64f`.

CP-025 and canonical runtime-owned DAG progression require a current fenced
owner to reapply its own node limit, retain earlier admissions, and return
`CapacityDeferred` without committing mapped input/start work when the ceiling is
full. A detached prepared receipt is host-local; it is not a portable lease or
authority to borrow a later turn. Two distinct rejection boundaries need proof.

## Existing local-turn schedule on genuine providers

Reuse `CapturedChildBridgeCannotBorrowANewerTurnOrItsLimit` and its real Hosting
friend/bridge, plus `DagPumpRunFixture.CreateAsync(...branches: true)`. Node 0 is
already `StartAuthorized`, node 1 is Pending, node 2 is Ready. No child pump runs.
This holds one logical DAG admission, not a physical authored body.

Prepare node 2/input 42 once. On one coordinator, capture an actual admission turn
F1 with limit 1. Require exact typed capacity deferral, no node/input/journal
append, unchanged original admission and no new child work. End F1, grant a fresh
F2 with a greater token and the same parent version V. The retired captured
bridge must reject locally with its specific diagnostic before any append; it
cannot use F2's larger limit. The new captured bridge with F2/limit 2 must accept
the *same* prepared receipt/input once. Require exactly one V+1 InputAdmitted,
correct ordinal/input bytes/fingerprint/deterministic child identity and one
matching durable child-start notice. Node 0 and all physical child streams remain
unchanged. Do not remap or create a replacement receipt to make the test pass.

Keep both bridges on the coordinator that prepared the receipt. A separate
relational reader can inspect committed evidence, but a different coordinator
must prepare its own receipt. Existing lower-replacement-limit/capacity-retry
multi-host cases retain their distinct proof. Run the same schedule with the
genuine InMemory, PostgreSQL and experimental SQL Server stores, without adding
a friend or public port.

## Separate native stale-fence cut

Local turn rejection alone cannot certify the provider fence. In a fresh run,
prepare the same eligible node and invoke the actual admission mutation with a
valid limit-2 F1/V. Hold the candidate batch immediately before forwarding it to
the real provider, after mapping/eligibility checks. Record the exact fence,
expected version, ordinal/input and proposed start intent. End F1, acquire F2
without a parent journal write, then release the old append. Require an actual
backend `DAG_STALE_FENCE` refusal, no parent/input/start effect, and the exact
closed `StaleFence` mutation result. Then F2 may admit the same receipt exactly
once. This direct internal mutation distinguishes backend rejection from the
captured bridge's local `IsActiveAsync` guard. Bound/release the barrier in finally.

The source audit found the same legacy-error/code mismatch repaired in G01 in
`DurableDagAdmission`. Reproduce this cut first; do not count an exception-type
match as a valid closed result. If reproduced, review a surgical translation at
this call site, preserving unknown protocol/storage errors. Do not automatically
rewrite creation/cancellation or the provider's public exception contract.

## Oracles and controls

Read the authoritative parent checkpoint payload/version/tail independently.
Capture actual attempted/accepted batches and native results through transparent
forwarding ports. Distinguish the original held start notice from new work;
select all three child kinds. Assert the complete exact input/start pair and no
child execution while pumps remain stopped. Administrative claim/lease turnover
is not a DAG journal write. No genuine version-conflict cut is claimed without
an intervening same-stream write; reuse existing provider certification for that
separate guard.

Source controls should remove capacity validation, bypass retired local-turn
validation, and omit the coupled start publication. Add a native stale-fence or
translation control only when the second cut reaches that exact boundary.
Every fault needs passing flanks, exact expected failed rows and restored source
bytes. No new model is warranted for the relational port of these schedules;
G04 owns the composite finite receipt/eligibility model. Record actual discovery,
source identities, provider results and Astra implementation/evidence review,
then commit before G04. Final-head hosted qualification remains G08.
