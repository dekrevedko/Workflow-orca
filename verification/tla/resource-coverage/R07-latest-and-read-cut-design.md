# R07 tests-only gate: latest head and split read observations

Entry a537833e follows the approved bounded quarantine-age checkpoint. Add
LatestHead and ReadCut to existing R07 wrappers (current10 to12/provider,
30 to36 native rows). No production/API/wire change is proposed. LegacyResizeReplay,
InMemory retry1, hosted pacing2, combined R07 qualification and R08 remain open;
full provisional target stays13 provider schedules/96 total native rows.

## LatestHead

Use the real selected governance store and configured mixed X1/Y2 fixture. Record
an actual modern resize A Applied response with original Snapshot. Independently
append one correctly checksummed but unreadable business envelope, then a valid
copy of the latest full state, at consecutive actual G ordinals. Audit through the
native store separately: exact ordinals, record IDs/format/checksums/payloads and
version; physical audit need not decode business JSON.

Construct a cold public management root over a transparent query-only governance
view of that same selected store. Capture actual LoadLatest versions, LoadAsync
(history) and Append calls; no counterfeit head on the ordinary branch. List/Get
and matched modern Resize(A) must return exact independently expected state/saved
response despite the earlier unreadable business envelope. Changed-intent Conflict
remains read-only. Capture per-call errors before named assertions so a history
implementation fault fails a named property. Native pre/post G identity/payload/
version must stay exact. Cold initialization may read latest in addition to the
operation read; do not demand one read for every cold call. A warmed List can
exercise the current single-head path separately.

Then append invalid latest business records after a valid predecessor, one shape
at a time, using actual expected-G appends and valid outer metadata. Require public
List/Get/new Resize rejection, zero history/append attempts and exact unchanged
native head through each query interval. Restore from known valid bytes using a
checked native append, outside that interval. Include unknown Kind and malformed
accounting/required state; no older fallback. Wrong-partition observations may use
a correctly constructed head for another partition through a clearly labelled
query view; native storage remains independently observed. Illegal format/sequence/
checksum combinations cannot be made by valid protocol constructors: reuse actual
provider damage tests, never claim a throwing view is physical corruption proof.

Existing54 includes actual PostgreSQL InvalidLatestRecordOrHeadFailsClosed and
DamagedHistoricalChecksumIsDetectedByAuditAndDoesNotInvalidateCurrentState;
SQL InvalidCurrentRecordInThePersistedDocumentFailsClosed,
EarlierDamagedRecordIsOnlyValidatedByTheFullAudit,
ReadingEmptyOrPopulatedHeadDoesNotCreateOrRewriteTheStateDocument and
LegacyDocumentReadsItsCountAsVersionAndIsOnlyUpgradedByAWrite. Keep their native
identities/counts distinct, rerun during combined R07, do not count them as new rows.
SQL old document-version handling is separate from missing resize response Snapshot.

## ReadCut

Prepare real A Held with complete original X/Y and B queued W, no body entered.
Actual expiry marks A.X only in G while its W cache remains originally unmarked.
Use the existing private-ownership-preserving ManagementReceiptView; extend only
its test observation capability. Each query ListPoolsAsync first awaits the actual
native call and captures the returned detached sample, then asynchronously waits
OUTSIDE the native transaction/turn. Start Get(A) and fully consumed Outstanding
on distinct query roots/gates. Prove both actual old-G samples hold A's original
full group/X marked and that neither query has loaded a checkpoint yet.

Independent native writers bypass the views: explicit native ReleaseAsync for A
promotes the queued B to full X/Y with distinct ticket IDs/exact generations+1 and
owner/routing, then actual A Drive commits WF-LEASE-LOST before any body entry.
This is controlled explicit holder release to exercise read interleaving, not proof
that elapsed time, diagnostics or guessed stop can safely release live work.
Record exact postwriter W(A)/W(B), G, native history/checkpoints and publication.
Release both read gates. Transparent event-store views log every actual checkpoint
version/hash/phase and observation sequence without altering results.

Always require returned A to use the observed W identity/LeaseLost phase and exact
ORIGINAL full group, null accepted confirmation, no rival IDs and no author call.
Keep all query-side write counters0. Native frames pre-query to both gates and
postwriters to completed queries must be byte/version/history-identical; the only
write delta belongs to the independently logged writer interval. Use direct public
calls for straddling, since ReadManagementAsync asserts nonmutation over its whole
call. Preserve serialized detached results through fresh/cold rereads.

The current implementation has one genuine old pool sample before later W. It
therefore exposes A.X marked from that sample while fresh A/Lost is unmarked; old
list B stays Queued/empty while fresh B is PendingCommit/full via actual private
proof. Log this as a concrete mixed-observation witness. It is NOT an additional
public promise that every future implementation samples G exactly once or returns
stale review marks. If an implementation takes further G observations, accept an
otherwise valid result supported by those actual observations. Do not count a
legitimate G refetch as a product mutation kill. Require the actual observed-W
phase/original immutable membership and nonmutation regardless of sampling strategy.

## Controls, review and qualification

Tests-only current positives may pass initially; no repair is inferred. Reachable
source faults: make valid-latest reads depend on full history; bypass latest Kind/
state validation while keeping a valid predecessor; infer A Held from stale G
instead of its actual Lost W; replace A original membership with B/current G facts.
Choose only faults that violate public guarantees, with exact named native failure,
all16 counters, native1 and two native0 flanks plus reverse patch/source restoration.
A changed observation strategy may change the reachability witness, not correctness.

No new ordering model is needed; reuse R02resize21/R06confirmation15 at combined
R07's actual committed source. No per-row provider/process/body/installed claims
beyond observed native facts. All new code and exact evidence need Astra6.2 review
and a coherent checkpoint before subsequent cases. Fetch master/check parallel
changes before reviews/commits and at least every30minutes. Keep historical evidence
and primary checkout dirty work unchanged; no fullR07/hosted credit from this gate.
