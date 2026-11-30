# R03 grant provenance, adoption and active-ownership confirmation

Status: approved for implementation by three Astra6.2 technical peers.
Entry7e0c4361, masterbc6f142b
integrated/freshly fetched. This case includes an existing-contract runtime repair,
not only verification. No production change has been made for R03.

## Confirmed gaps and authority

durable-runtime's lexical/serialized-governance requirements, quality-and-
verification's four-cut crash scenario, MG-065 in numbered management and selected
mode matrix §17 require pending workflow obligation -> governance reservation ->
workflow activation -> governance active-ownership confirmation. The four exact
friend gates are post-commit cuts; repeat facts must remain immutable/equal.

Current ReportLeaseBarrierAsync fabricates partition default and substitutes max
ticket generation (or0) for governance version. R01 native proof independently
observed nondefault partition/head2 versus default/1. Driver code reports B3 and
B4 consecutively after the same workflow activation, with no intervening durable
governance confirmation. Journalled-suspension recovery can activate without
either callback, and an already-Held restart can reach a body without the missing
confirmation phase. IReadOnlyList currently exposes its backing array and record
Equals compares list references rather than complete ticket contents.

The repair implements the existing four-stage contract. It does not change the
canonical requirements to accept these defects. It introduces private protocol
state and an additional idempotent governance confirmation commit before first
protected body admission; its write/read/storage cost and upgrade limitation must
be explicit in closeout and prerelease notes. It is distinct from trusted protected-
work STOP confirmation and cannot release capacity or erase ambiguity.

## Internal boundary and semantic state

Use an engine-owned internal capability analogous to IScopedReservationCloser,
implemented by the selected SerializedResourceGovernanceAggregate through the
existing Engine.Durable -> Durable.Hosting friend edge. Keep enum/fact/gate internal
and exactly four barriers. Add no test friend edge or public/provider-storage gate.
The existing LoadLatest/AppendAsync/AppendIfCurrent provider contract remains the
transaction boundary. Actual application protocol must run identically with the
Null certification gate; gate presence controls observation/allocation only.

Private hosting full-state metadata records semantic reservation provenance and
active-owner confirmation receipts, never serialized gate DTOs or observer flags.
An occurrence is keyed by exact instance/generation/obligation/fiber/scope/token.
A new direct grant or FIFO promotion captures the owner checkpoint actually
validated by that winning append, the successful governance commit version, the
complete normalized request and immutable original ticket facts. Batch promotions
share one governance version but have distinct owner versions/tickets. All release,
resize and stop-confirmation promotion paths must use the same origin stamping.

Acquire's normal and evidence-returning paths must share the exact same mutation
core. Prefer an internal result/proof bridge over changing public Runtime.Protocol
DTOs or passing test hooks into provider storage. Receipt data may be returned
from the winning core or read from current full state, without searching old
records. Never use current head, caller ExpectedStreamVersion, max generation,
per-actor cache or a lost proposal as historical grant provenance. A losing W CAS
may legitimately have observed/emitted B2 from the same winning reservation.

## Causal version anchors and immutable facts

These are causal positions, not an invented simultaneous cross-store transaction.

| Cut | Workflow anchor | Governance anchor and known ticket facts |
|---|---|---|
| B1 WorkflowPendingObligationCommitted | Actual successful normalized-pending W commit | Actual partition version observed during validation before that W attempt; no tickets |
| B2 GovernanceReservationCommitted | Owning checkpoint version guarded at original grant/promotion | Original winning reservation G commit and its frozen complete ticket snapshot |
| B3 WorkflowActivationCommitted | Actual successful activation W commit, including recovered journalled activation | Original reservation G anchor and immutable reservation identity; do not relabel a later head |
| B4 GovernanceOwnershipConfirmed | Actual active-owner checkpoint guarded by confirmation | Successful semantic confirmation G commit and frozen confirmation snapshot |

Modern re-entry either emits the exact preserved causal fact or omits an optional
duplicate; it never rebinds old B2/B4 to later unrelated W/G progress. Only a winning
activation emits B3. Original reservation snapshots remain distinct from later
review-mark projections. Then-known immutable ticket coordinates are checked
against the actual record at the reported causal sequence. Phase-time review
metadata is frozen at that causal cut rather than borrowed from current tickets.

Defensively copy/sort the whole ticket sequence into immutable storage at every
fact boundary, including constructor/with paths and deserialization. Define and
test structural equality/hash over all scalar fields and ordered ticket values.
Caller array mutation and observer IList writes must not change an emitted fact.
Fast-path Null gate before building observer DTOs.

## Durable active ownership and every admission path

Fresh confirmation reads the current full governance record and owning checkpoint.
Validate exact active lexical occurrence, complete original journalled ticket set,
token/holder/units/provider generations and live workflow/fiber ownership. Fresh
confirmation appends one semantic active-owner receipt using governance CAS and
the checkpoint fence in the same provider transaction. It changes no reservation,
queue, units or ticket generation. Stale W/G proposals commit no receipt. Preserve
actual returned versions and recompute from latest state on conflict.

An existing causally matching confirmation is idempotent: revalidate present
ownership and exact original tickets with a coherent version-bracketed read (or
equivalent serialized proof), then return its original receipt without appending
or replacing its anchors. A later unrelated sibling checkpoint or governance
resize/mark does not rewrite the original confirmation. Current closure, quarantine,
missing/replaced tickets or mismatched occurrence cannot be authorized by an old
receipt. Confirmation proves logical active ownership; it never proves protected
work stopped, clears AmbiguousHeld, or makes it trusted-stop-confirmable. Legacy
AmbiguousHeld remains subject to the existing leased retry/physical-return rules.

Require the phase on the direct activation path, recovered acquired-journal path,
FIFO adoption and already-Held restart before any new protected attempt admission or redispatch. A persisted
AttemptInFlight must not bypass confirmation: preserve its operation ID, attempt
ordinal, deadline and ambiguity, and check before the actual protected dispatch.
Use complete committed grant evidence as the authority, not a possibly partial
nonempty lexical ticket cache. Step-admission workflow CAS must still reject a
later cancellation. Handle missing tickets as LeaseLost with retained remaining
capacity; absent/corrupt owning obligation stays fail-closed. No scope exit/physical
release behavior may be inferred merely from a confirmation receipt.

B3-to-B4 tests must show zero confirmation records/body entries at B3 and exactly
one matching semantic confirmation with zero body entries at B4. A pure unrelated
version/mark change can retry/succeed; closure or one-ticket loss/replacement cannot
produce a false confirmation or body. Normal Null-gate execution must satisfy the
same protocol.

## Legacy and private-format compatibility gate

Optional private JSON fields must read existing v1 records under current strict
constructor/null handling. Preserve current head-only recovery and all existing
tickets. An absent optional proof is legacy; a present null, malformed or
mismatched proof fails closed and cannot fall back to legacy. Validate present
proof structure and self-consistency without masking
the existing active-owner missing-ticket LeaseLost contract.

Old records may have no provable original grant W/G anchors, especially for prior
promotions. Do not scan all history during ordinary recovery or synthesize them.
Suppress an unprovable historical duplicate B2; preserve complete ticket ownership.
A still-active exact legacy owner can obtain a fresh guarded semantic confirmation
using actual current W/new G evidence. Do not call that a reconstructed old grant.
For a newly recovered activation lacking original provenance, read one authoritative
full G head and verify the complete exact journalled reservation immediately before
preparing the activation W append. Retain that actual partition/version and frozen
snapshot across the W CAS. Only its winner emits the new B3, anchored to that
observation before the successful activation. This is neither historical B2 nor
an atomic simultaneous W/G snapshot. G invalidation after observation does not
make B3 false; B4 must revalidate and reject invalid ownership before dispatch.
Missing/replaced tickets before observation prohibit activation/B3. A losing W
CAS emits no B3. For already-Held legacy state, omit historical B3 and obtain fresh
guarded B4. Also cover legacy AttemptInFlight with the Null gate before redispatch.

Older readers can ignore additive private fields, but older writers may discard
them and skip the repaired phase. Concurrent old/new writers are unsupported for
this repair: drain old writers before enabling the new version. Qualify old-read/
new-write and new-read/old-shape separately; explicitly demonstrate older-writer
loss as a compatibility limitation, not a passing rolling-upgrade claim. Keep
receipt retention bounded by exact occurrence/ticket/release/tombstone lifetime.
Close/transfer must retire or move proof in the same governance batch as the exact
ticket change. Retained tombstones cannot authorize anything; purge is allowed
only by verified instance retention, and active/quarantined ownership blocks it.
Test direct release, STOP confirmation, replay after closure, and new occurrences.
No historical proof may silently authorize a new occurrence after cleanup.

Migrate compiled standalone barrier/synthetic callback fixtures to actual selected
hosting paths where they claim four-cut conformance. Legacy shape-only tests may
remain labelled as such; they cannot supply invented product versions. Preserve
public provider interfaces, exact friend graph and public API baseline. A required
private protocol field/change receives implementation/evidence review and exact
package/guard qualification.

## Runtime/provider/process experiment inventory

Freeze exact names/counts after reviewed implementation/discovery. Minimum groups:

- Four individually named mixed-pool cuts on each of InMemory/PostgreSQL/experimental
  SQL Server. Use a nondefault partition, unrelated prior G commits and unequal
  units/provider generations so generations cannot masquerade as stream versions.
  At target cut independently read actual W/events, G record at causal sequence,
  complete tickets and admission counters. Stop before the next protocol command.
  Recover exactly once, preserve original grant/token, then exact release and
  distinct per-pool successor generations, or isolated exact restoration.
- Same reservation with two claimants and a losing workflow CAS, before/after
  activation; do not require the loser to emit all stages or be a unique B2 observer.
- Owner checkpoint advances between caller read and eventual winning admission
  without closing the scope: original grant proof must use the checkpoint actually
  guarded, not caller ExpectedStreamVersion. Cold direct/FIFO adoption after pure
  unrelated G writes and independent review marks preserves original B2 coordinates.
- Reservation/preactivation closure and compensating-release receipt gap: both
  original tickets, no duplicate debit, exact once-only workflow release and rival
  successor preservation. Separate actual promotion publication cut from later
  authoritative adoption; do not call late adoption the literal promotion callback.
- Closure versus fresh confirmation at B3->B4, pure unrelated version drift, and
  exact second-ticket missing/replacement provider-integrity controls. Inspect
  the rejected attempt before automatic retry. Body entries remain zero where
  ownership cannot be confirmed; no stale active receipt may be recorded.
- Two fresh B4 confirmers prepare against the same active W and G head. Exactly
  one appends; the loser reloads/revalidates, both return the same original B4 and
  G advances exactly once. This is distinct from the two-B2-claimant experiment.
- Legacy missing provenance, acquired-journal gap, already-Held restart and Null
  gate protocol; immutable fact mutation/roundtrip/equality and replay after drift.

For OS-death claims execute four real controllers per relational backend (8 cuts),
using the existing provider-test explicit worker pattern. Only ProviderCertification
constructs the engine-internal gate. Controller/worker communicate unique complete
PID-tagged markers, block on the friend gate, independently inspect real stores,
kill only the child PID it launched and await OS exit. Fresh second process uses
fresh DI, same partition/definition/start key and exact persisted occurrence.
Use a dedicated real database-backed physical body-entry/return counter so an
in-process CountedStep cannot masquerade as cross-process evidence. Prevent other
pumps from driving the instance before controlled release; cleanly settle workers.
No DB-server restart or physical-work resumption claim follows from these cuts.

Retain existing13 ResourceGrant profiles as their original bounded sub-specs. Add
a small separate proof/confirmation experiment only for the new ordering gap:
independent W/G versions, two concrete abstract ticket tuples, direct/promoted
receipt provenance, two claimants, one bounded unrelated G/review/W advance,
closure/replacement between B3/B4, concurrent B4 confirmation and immutable
emitted evidence. The oracle derives
causal cuts from committed state/history, not the same projection helper. Named
faults must distinguish default/max-generation, latest-head/caller-version rebinding,
stale/lost proposals, blind/missing confirmation, omitted W/G fences, partial
identity and rewritten replay receipts. Include positive drift/replay/loser/closed
confirmation witnesses; keep safety bounds and lack of progress/refinement explicit.

Source-removal controls must reach unique named real state/fact/body assertions,
not fixture shape, timeout, compiler failure or an unintended earlier guard. If new
legitimate defenses move a prior R01/R02 mutant's first failure, review a faithful
control/oracle successor rather than weaken the defense or carry old passing credit.
Raw binary patches, native reverse checks, exact restoration and positive flanks
remain mandatory. Preserve all historical R00/R01/R02 evidence at its executed head.

## Completion order

1. Resolve the provenance/legacy design gates with Astra. Record the real missing
   confirmation and metadata failures in regression tests before production repair.
2. Implement the shared internal protocol/receipt, all activation/recovery paths,
   immutable facts and only necessary fixture migration; review implementation.
3. Add bounded formal/control/provider/process coverage and reviewed capture/registry
   successors. Commit the exact source before frozen qualification.
4. Qualify actual three-provider names,8 OS cuts, normal/witness/mutation profiles,
   exact package/API/friend/source guards and affected R01/R02/durable regressions.
   Obtain Astra evidence review, save compact proof, commit R03; progress to R04.
5. R08 freshly qualifies the final actual head and hosted artifacts/checkout; no
   merge/release or external-session approval is inferred.
