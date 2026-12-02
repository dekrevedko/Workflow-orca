# R07 inherited scoped fixture successor

Separate from the first three query repairs. The unchanged pre-repair archive
contains20 actual Hosting GovernanceRecovery rows:12pass/8precondition failures.
The two FIFO cases and six receipt-integrity cases never create a scoped grant
because their aggregate has no owning workflow store. This proposal corrects only
test preconditions, preserving the product's canonical-W and guarded-G requirements.

Use an actual InMemory workflow/event/governance backing. A helper builds a public
durable definition with the exact requested pools/units and a counted no-entry
step inside AcquireResources. A DagEventStoreProbe wraps the shared event store;
its AfterAppend callback throws a fixture interruption only after a real committed
checkpoint first contains this resource obligation in Queued with no tickets.
The public registered handle StartOrGet reaches this native B1 cut. Re-read its
actual persisted checkpoint from the backing store and require exactly one live
resource obligation/fiber and zero body calls. Extract the minted instance,
holder, token, fiber/scope and normalized requirements; never invent those bindings.
Do not add a Hosting.Tests friend for the private R03 certification gate.

Each restarted SerializedResourceGovernanceAggregate receives the same backing
workflow store and native checkpoint-guarded governance store. RequestedAt remains
the test's independent UnixEpoch+seconds value, preserving submission-order/FIFO
versus requested-time permutations. It does not replace canonical W owner facts.

FIFO: create all three genuine pending occurrences, then submit in known first,
second, third order through actual Acquire. Require first Granted with two tickets,
second/third Queued, real review marks, first confirmation release and exact
retained receipt, idempotent restart, second promotion with fresh generation2
tickets, then second release promoting third. Compare minted holder identities in
known submission order instead of literal invented holder strings. Keep capacity,
queue, immutable original tickets and generation assertions; body count stays zero.

Receipt variants: create one genuine pending W occurrence; require actual Granted
and exact full ticket group, then actual normal release and an exact retained
unconfirmed scoped receipt. Only then alter the selected receipt's existing shape
through the original controlled native latest-record append. Fresh HeadOnly reads
still prohibit full history. Valid empty receipt remains a decoding/closed-token
compatibility case, with still-live unchanged W and exact Acquire Rejected reason
"Lease occurrence is closed." so missing W cannot accidentally satisfy rejection.
The five malformed variants must fail visible latest-state decoding and leave G
and W unchanged. They do not claim a normal current writer produces damage.

Keep54 original compiled identities and exact counters. Retain the eight original
failures historically; freshly execute all54 and review the concrete source diff
before committing the fixture successor. No production relaxation, unscoped grant,
new private friend, or passing credit from an initialization failure is permitted.
