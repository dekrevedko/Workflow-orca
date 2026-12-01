# R07 initial native baseline and bounded repair

Parent:9a92df2e7df0d5f70e4a458396b83578e5c6879c. Master9131aacc remains
integrated (fetch2026-12-01T09:55:02Z; no primary-checkout paths changed).
Five new test files; production is byte-identical to the parent.

The initial four schedules on each selected provider actually execute12 rows:
3pass and9ExpectedRed. Native exit is1 for each provider; each TRX records
4executed/1passed/3failed and zero in all other12 counters. FullView passes.
ActivePartial fails only R07.FullOriginalGroupDisplayed; AdmissionVisibility
fails only R07.NativeGReservationVisible; PoolStateAndCreation fails only
R07.FutureReviewDeadlineVisible. Later assertions after each red are unqualified.
Raw actual W/CP/G cuts, names, output, native exits and test source are archived
with SHA256/lengths in R07-baseline-manifest.json and R07-baseline-native.zip.

All24 existing R02 rows passed unchanged before any repair, preserving the old
null-deadline expectations as historical evidence. Fresh compiled discovery finds
54 existing current-state rows: Hosting20, InMemory6, PostgreSql13, SqlServer15.
Their execution is46pass/8failed. The eight Hosting failures are fixture failures:
protected Acquire is attempted on a standalone aggregate without a workflow
store/canonical owning occurrence, now rejected before creating tickets. Two FIFO
rows fail their initial ticket count; six receipt-shape rows index an absent
receipt. These are neither R07 product reds nor passing credit. Preserve them;
repair fixture preconditions only after a separate reviewed source successor.

## First product repair proposal (review required)

1. For activated obligations whose current checkpoint contains a complete active
   workflow ticket group, use that independently validated group instead of the
   lexical cache. Reuse R06 IsCompleteGroup/Retain, including instance, holder,
   fiber/scope, unique positive IDs/generations and exact normalized requirements.
   Keep the current lexical display fallback in this first bounded repair; its
   quarantine/integrity successors need their own native baseline and review.
   No global journal read, checkpoint write or dispatch is introduced here.
2. For an observed Queued/PendingCommit obligation, a complete candidate group
   from the sampled pools is only a candidate. Ask the existing private selected
   governance ReadLeaseReservationAsync with exact owner, request, group and
   captured W. Only a returned proof establishes PendingCommit/full tickets.
   Use the proof's detached group. No bare hint, cache union, history guess or
   fabricated original position. Legacy proof WorkflowVersion=null is explicitly
   a current ownership observation, never a historical B2 stamp. A genuine queued
   waiter without such a proof stays Queued/empty. W and G samples stay separate;
   no retry protocol or cross-store atomicity promise is added.
3. ManagementSnapshot computes the minimum non-null review deadline across all
   held tickets, including future unmarked tickets. Remove only the review-mark
   filter. Reservations, FIFO, debt, operation identities and recorded response
   replay remain unchanged. Existing modern snapshots keep their original saved
   deadline values; no historical response rewrite or legacy policy change.

Current R02 successor oracles must explicitly replace each null expectation in a
held state with its independently retained original or known newly granted pool
deadline, including unmarked Y in MixedPoolDebt. Empty states retain null. Exact
Applied responses use the original grant's X deadline; A replay must remain equal
to the actual A response after B. All four schedules stay selected across all
providers. Review the precise diff and freshly execute all24; retain old raw TRXs.

Unknown/numeric phase handling, immutable review identity joins, terminal original
history reconstruction, quarantine time/API/wire changes, legacy resize policy,
latest-head/read cuts and genuine hosted failure pacing are outside this first
repair. Their R07 gates remain open. The saved complete design and final R08
installed-provider/actual-final-HEAD hosted gates remain in force.
