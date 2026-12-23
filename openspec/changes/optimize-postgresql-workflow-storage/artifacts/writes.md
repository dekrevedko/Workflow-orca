# PostgreSQL write decisions

The phase 2 Release selection passed 212 tests. The candidate is the isolated [two-command batch](authority.patch) over 80b9f231, SHA-256 667726171df788bf152d6288e1fc21a8edc9a63eb9f1c0dd5b1fb726193a793c. Repeat the [baseline](baseline.md) profile in a new directory, passing the patch path as the final argument for the second build. Run [append.py](lab/append.py) against each directory. Keep production on stock.

## Dependencies and competing writers

| Path | Protection and result dependency |
|---|---|
| Workflow append | Set local bounds. Prepare a wait if present. Lock event IDs and stabilize membership when applicable. Acquire aggregate identity and reject DAG collisions. Take distinct ordinal start locks. Discover routes, lock storage keys and compare revisions. Recheck event identity and pending intent under lock before authority. |
| Pending acceptance | Event ID precedes start key. Re-read committed bindings after the key wait and check input, definition and contract before any materialization or routing. The advisory hash serializes collisions but never establishes equality. Recovery takes the same applicable key before mutation. |
| Membership and inbox | Pending membership routes contribute to ordered storage protection. A changed revision aborts the append. Neither routing reads nor a prior candidate can authorize writes. |
| DAG | DagRunSqlStore shares the aggregate advisory namespace. A kind conflict must precede effects. No batching across owners, run replay or child settlement. |
| Authority and append | After the authority lock, check current database time and the monotonic floor. Save and commit required rejection evidence even on a denied election. Only then can a successful election check expected position and apply events, checkpoint, inbox, membership, stream, start, outbox and projection operations. Keep late controls, governance, claim receipts, wait insertion, authority save and commit in order. Never combine separate authority transactions. |

The batch changes no edge in this order. INSERT may return exactly one marker or none. The next statement is unconditional and gets a separate READ COMMITTED snapshot even if INSERT waited for another transaction. Its locked row must exist exactly once. Validate protocol and incarnation and reject a null existing payload. Dispose the reader before initializing a fresh row and reading the clock. A failed, short, cancelled or malformed batch exits the entire transaction. No retry or continuation inside the batch. A lost commit reply still requires existing identity reconciliation.

## Comparison and decision

| Evidence | Stock | Batch |
|---|---:|---:|
| Execute calls per start including output read | 104 | 92 |
| Workflow start append calls | 23 | 22 |
| Existing fenced append calls | 22 | 21 |
| Separate commits | 12 | 12 |
| Windows first large client CPU, ms per 12 | 609.375 | 750 |
| Windows second large handle median, ms | 138.57 | 140.76 |

[Clean control](stock.json) and [batch](authority.json) each verified 120 starts including warmups. All 96 measured starts per build have one start and one fenced workflow commit. [Stock](pgClean-append.txt) and [candidate](pgBatch-append.txt) rows show placement, pass, append, Execute calls, median sum of observed command durations and median commit duration in ms. These are partial command timings, excluding result consumption. The other ten saved calls belong to separate authority transactions.

The candidate passed 17 focused Debug tests across authority and worker selection including the blocked cancellation, single-slot reuse and rotation schedules. Reject promotion. The 11.54% call reduction clears the primary bar but first-pass Windows large CPU grew 23.08%. Opposite movement on the repeat makes attribution uncertain. It does not clear the per-cell budget. No pooling change, delayed durability, mixed deployment or combination is justified.

## Conditional insert

The [reservation probe](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlConditionalStartTests.cs) uses the installed hash exclusion constraint and one prepared key, retaining the ordered guards and rolling the isolated write back. A zero-row RETURNING result cannot distinguish a matching receipt from a conflicting input or binding. This statement could only replace the final insert, already one call. It does not replace pending-intent, contract, DAG or route checks. New starts cannot move that insert to the front without violating existing protection order. Reject the early decision and retain the ordered append. No speedup is inferred from the isolated probe.
