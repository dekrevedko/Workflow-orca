# R06 — native baseline and minimal repair proposal

Baseline parent:11f3d9adec720025d3633755b31518c3262df96b. Five new test files;
no production edits. This is the explicitly permitted initial subset,3 schedules
on each of InMemory/PostgreSql/SqlServer,9 actual rows:3pass/6ExpectedRed.
All three native test invocations returned1; each TRX has3executed,1passed,
2failed, and zero in all other12 counters. No unimplemented row earns credit.

Each provider passes FullReleased. PartialReleased fails exactly
`R06.CompleteOriginalGrantCloses`; MatchingPartialReceipt fails exactly
`R06.PartialReceiptCannotSelfAuthenticate`. Neither red is a provider exception,
compile failure, timeout, skipped row or fixture rejection. Raw cuts show real
post-admission termination with no author entry, native Q and original X1:g2/Y2:g1,
complete acquired journal, queued rival, no receipt, before any historical overlay.
The partial checkpoint is an actual coherent expected-W append; the synthetic
receipt only decorates the selected returned lookup after genuine full G release.
Real underlying G transfers both pools to the rival once in both red cases.
The first red remains Q; the second becomes Released with just X in its cache.
Partial histories/receipts are controlled integrity fixtures, not claims that a
normal writer or these providers produce corrupt data.

## Proposed product boundary, pending Astra review

1. Remove lexical LeaseTickets as an independent authority for Q closure. Validate
   a duplicate-free original workflow group against the exact instance/holder,
   fiber/scope routing and complete normalized request. Validate full receipt
   membership against that original, including IDs, pools, units, provider
   generations and routing. Mutable ReviewMarked does not define identity.
2. For confirmation/startup terminal targets with empty active projection, lazily
   read only the selected Q target's workflow journal after a usable receipt is
   available. Use only the prefix at the captured target checkpoint W, relying on
   the provider port's ordered one-event-per-version stream. Require the complete
   prefix to exist; reject missing or more than one matching original acquisition.
   Matching is by immutable target occurrence, original generation and request;
   the receipt, current G, rival grant and cache union never select the original.
   Appends after captured W cannot influence selection. Keep native expected-W
   publication and reload from the outer loop after conflict. Do not swallow I/O.
3. Share the exact group predicate with the reachable live reconciliation path,
   whose complete active W grant is already independent authority. Fill the full
   original ticket facts in the Released tombstone, adopting valid receipt review
   metadata only after identity validation. Preserve ordinary no-ID release gaps,
   governance statuses and legacy wrong-ID precedence.
4. Do not read unrelated histories during global discovery, no-receipt polling,
   or already settled idempotent replay. A passive event-store probe will assert
   this. No new public API, schema or independently mutable proof cache is needed.

Remaining design details to verify before coding: acquired events have no token
or explicit generation, so bind their holder/fiber/scope to the target and the
generation established by preceding lifecycle facts; do not infer a token from
the returned receipt. Preserve null root scope, distinguish original acquisition
from a second conflicting matching acquisition, and retain conservative behavior
when independently bound authority is unavailable. If this cannot be established
from the existing journal, revise the design before introducing another authority.

All24 reviewed native rows,6 existing SQL controllers with retained process
artifacts,15 model profiles, reachable source controls, current-source regression
and packaging/guard/spec gates remain open. This packet establishes the need and
bounded repair direction; it is not R06 completion or production repair approval.
