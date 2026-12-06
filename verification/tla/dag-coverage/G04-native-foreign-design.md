# G04 additional native correspondence gate

The model distinguishes an unregistered copy from an original receipt registered
by another coordinator. Existing native copied-receipt coverage uses `with { }`
within one coordinator; it does not discriminate an accidentally static registry.

Use two genuine service roots over one persisted run, with separate coordinator
instances and installed identical descriptors. Prepare node B/input 42 in root A.
Under A's live limit-1 turn, require CapacityDeferred (not IntegrityConflict),
proving A owns that exact strongly held receipt. End A's turn. Acquire B's live
limit-2 turn and pass the same object, without cloning: require IntegrityConflict,
unchanged checkpoint bytes/version/tail and no new child work. Then prepare B's
own distinct receipt *after* rejection and commit it once under B's unconsumed
turn. Compare exact stored input/child and actual start notice; original admission
stays unchanged and no child pump runs. Keep both receipts strongly referenced.

Run InMemory, genuine PostgreSQL and experimental SQL Server. InMemory shares the
store but not the service roots/coordinators; SQL roots independently connect to
the same database/schema. Fresh root is not a new process. The existing original
start notice can be held to distinguish new work from retained work.

Control: make the admission registry static while retaining reference equality.
The new cross-registry case must fail while the existing same-owner copied-object
case still passes. Run the two named tests between passing flanks and restore
source exactly. No product change is proposed. Astra design approval precedes
implementation; implementation/native/control evidence need separate review.
