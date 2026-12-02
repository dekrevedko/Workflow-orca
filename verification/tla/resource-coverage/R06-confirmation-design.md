# R06 — confirmation receipts and quarantine closure

Draft design for Astra6.2 review; no R06 production repair or passing credit yet.
Entry source f5e1ded3d6518987d02c11f533dc19282b7b52bc; master9131aacc is integrated.
R05 is locally qualified atc803, with its own committed packet. Earlier approvals
do not qualify this case or a later tree.

## Authority and remaining questions

Canonical owners are durable-runtime scoped lease requirements (exact immutable
occurrence/group, quarantine, trusted stop and total precedence), and
management-and-querying's advanced recovery/diagnostics contract. A fresh unused
ID may win governance and return Released; a retained or competing winner gives
AlreadyConfirmed. Those statuses describe governance. They do not authorize a
workflow tombstone from a malformed/mismatched receipt. Preserve the existing
status split, confirmation-ID precedence and no-ID ordinary-release gap behavior.

`DurableResourceLeaseRecovery.CanCloseQuarantinedLease` currently prefers any
nonempty lexical LeaseTickets cache. Its fallback gets current checkpoint active
tickets from LoadLeaseRecordsAsync, not original history. Terminal replay can clear
that active projection. Source candidates are:

- Partial cache X rejects a genuine original X+Y receipt.
- Partial cache X can accept a synthetic X-only receipt matching that cache while
  independent original workflow acquisition is X+Y.
- Empty cache plus empty terminal active projection cannot reconstruct X+Y.
- Publication can retain partial/empty ticket facts even if its phase/accepted ID
  is repaired. Public post-confirmation facts must identify the original group.

These are hypotheses until controlled native schedules reproduce them. Partial
and damaged caches/receipts are explicitly historical/integrity fixtures; no
ordinary production writer or selected provider is claimed to generate them.
An original acquisition must be identified independently of the receipt, current
surviving governance tickets, a promoted rival or a cache/receipt union.

Acquired events name instance, holder, fiber, scope and full tickets, not the token.
Holder/protection keys are distinct hashes of the committed occurrence. Correlate
the target token and immutable obligation with the exact occurrence and original
normalized request; validate duplicate-free nonempty complete membership, IDs,
pool/units/generations and immutable routing. Legitimately updated ReviewMarked is
not stable identity. Preserve root ScopeId=null versus private proof string root.

## Native inventory and seed

Reuse the real selected-governance fixture foundations from R05 through a new
case entry point/registration, without expanding R03/R05's existing case enums.
Configure X1/Y2 and a real queued X1/Y2 rival; the original group has X generation2
and Y generation1. Prepare the original admission through the committed B4 and
attempt-admission boundary. Terminate before author entry. Require native workflow
Quarantined, original full G tickets, no receipt, and zero author invocations
before preparing any historical cache variation. This is after activation;
pre-activation compensation would be the wrong cut. Known zero physical entry
establishes truthful absence for these fixtures, not a general external-stop test.

Use eight named logical rows on each provider,24 rows total:

| Row | Native boundary and immediate oracle |
|---|---|
| FullReleased | Ordinary complete cache; real public confirmation returns Released, publishes exact original group/accepted ID once, promotes a distinct rival group once. |
| EmptyAlreadyConfirmed | Terminal active projection and lexical cache empty; genuine G release commits before W, fresh public call returns AlreadyConfirmed and repairs full original group/accepted ID from independent authority. |
| PartialReleased | Historical lexical cache contains only X, journal remains complete; genuine first public call returns Released and closes the full X+Y occurrence, never an X-only tombstone. |
| PartialConfirmerRace | Two callers with distinct IDs prepare real same-base G proposals; one wins, the other gets actual native conflict/AlreadyConfirmed and publishes the winner. Hold original response until competing W publication. Force an observed stale W append/reload, preserving an independent intervening sentinel before retry. |
| MatchingPartialReceipt | Independent W acquisition X+Y, lexical cache X, synthetic returned receipt X. Preserve genuine G status but reject W closure/accepted ID, with no second G release or extra rival ticket. Restore full receipt and require eventual exact repair. |
| WrongStableTicket | Actual full receipt is decorated one fact at a time: Y ID, generation, units, routing and duplicate/missing member. Each named subcase preserves W quarantine on invalid evidence; valid complete evidence is the positive flank. Record every variant separately in native output. |
| StartupGap | Full original W grant, partial terminal cache, genuine retained G receipt. Fresh StartOrGet/release-gap path repairs the full original group without author dispatch, further G release or duplicate lifecycle/release facts. |
| NoIndependentAuthority | Controlled bounded-history view provides no unique matching original acquisition while terminal active projection is empty; a plausible full cache/receipt must not invent original authority. Also test ambiguous/conflicting acquisition evidence if a history resolver is introduced. Restore independent evidence before valid repair. |

The race must prove real native G winner/conflict and actual expected-W loss and
reload, not merely final ID agreement. Distinguish preexisting receipt lookup,
post-provider AlreadyConfirmed and subsequent AlreadyConfirmed replay. Before and
after replay retain complete W/G history, binding and ticket facts. A denied W
close after valid G release does not mean A's tickets are still physically held:
assert actual G and rival ownership separately. Only the public governance result
may remain Released/AlreadyConfirmed while the corrupt projection stays Q.

Public diagnostics are checked for normal full projections and exact full released
tombstones. Record pre-confirmation partial/empty historical diagnostic projections
without claiming they are complete; any broader current-view recovery gap is
explicit R07 work. No status-only repair may leave a partial Released projection.

Reuse all six explicit LeaseConfirmationRace SQL controller rows:3 schedules per
provider, four actual killed winners and two live-winner responses, with their
separate verifier and legacy split-ID repair processes. They cover one ticket,
not the new two-pool authority question. Retain process proofs outside temporary
cleanup before taking credit. Do not turn six controllers into six kill claims.

## Repair boundary, conditional on a reproduced red

Obtain Astra review of the exact native baseline and minimal repair before product
edits. Resolve original evidence lazily for the selected quarantined target only
when publication is pending and a usable receipt exists; do not read every
workflow's full history during the global discovery scan, no-receipt polling or
settled idempotent replay. A complete validated active W projection may be a fast
path. Terminal/partial cases require uniquely bound original acquisition evidence.
No missing, mixed or ambiguous history may be guessed with First/Last/union.

Bind any new read to the captured target W or recheck that W did not change before
using it. Preserve the existing expected-W native append and full reread after
conflict. Reuse authority validation in confirmation, startup gap and reachable
live reconciliation; do not silently change an invalid receipt into LeaseLost.
Preserve ordinary no-confirmation-ID release-gap semantics separately. Require
complete request coverage and the published full original ticket facts. No public
API, SQL schema, independent mutable authority or retry protocol is presumed.

## Formal reuse, controls and qualification

Reuse all15 LeaseConfirmationRace profiles unchanged:2 normal,10 witness,2 mutation
and1 assumption. Eight witnesses cover source reachability; two retain historical
identity defect traces. HistoricalAccounting checks limited accounting invariants
under historical behavior; it is not source identity safety. Only Source combines
source safety and GapCloses with weakly fair Repair. DisabledRecovery selects sole
GapCloses, requiring native13/empty queue and a real lasso/stuttering trace. Other
negatives require exact named/native12 traces; normals require complete zero queue.

The model separates receipt winner, reads, expected-W publication and recovery,
but abstracts one unit and assumes valid membership. It does not prove grouping,
history-at-W, malformed receipts, unknown authority, cross-token legacy behavior
or full diagnostic projection. Native assertions and reachable source controls
bind those facts. No new model is required if repair uses one uniquely bound
original at the same observed W and the existing CAS/reload protocol. Introducing
another independently changing selector/authority or reading beyond that W
reopens the bounded ordering-model design gate before implementation.

Select actual reachable controls after baseline: prefer nonempty partial cache;
omit stable Y identity/generation; use receipt as expected group when independent
authority is missing; publish losing caller ID; bypass expected-W under observed
native conflict; and publish only phase/ID while leaving partial tickets. Controls
need exact named row/message/stack/native1, two native0 flanks, all sixteen counters,
reversible raw patches and byte-exact clean HEAD/tree restoration. No compile,
timeout, empty or skipped row earns credit.

Freeze reviewed source/registries and current guard/package successors. Freshly
run24 new provider rows,6 inherited SQL controllers,15 profiles, selected controls
and affected R03/R05/regression/package/Infrastructure/strict gates on actual source.
Recheck master/parallel changes at least every30minutes and before review/commit.
Preserve all historical evidence and primary dirty work. Peer-review native packet,
commit R06 closeout before R07, and keep final actual-HEAD hosted proof under R08.
