# Regression baseline

The [certification matrix](../../../../tests/OrcaCore.ProviderCertification/OutboxTargetCertification.cs) replaces the characterization probe with independent assertions. It ran against providers and a test store that are unchanged from commit `b05054e5`. [Every result](regression-baseline.tsv) is retained.

| Store | Cases | Failed | Failing shapes |
|---|---:|---:|---|
| InMemory | 128 | 35 | custom, continuation, DAG ready, DAG start, event without identity |
| PostgreSQL | 128 | 28 | custom, continuation, DAG ready, DAG start |
| SQL Server | 128 | 35 | custom, continuation, DAG ready, DAG start, event without identity |
| Reusable test store | 8 | 5 | custom |

All 103 failures are requests for `Pending`, `Claimed` or an undefined value that returned true on a live claim. Each shape fails for all seven refused values on the listed stores (five on the test store). Every other case passes, which records the behavior the correction must preserve. A failing refusal stops at that first assertion, so its evidence comparison and follow-up marks run only once the correction is in place.

- Refused targets are 0, 2, 5, 999, the largest and smallest integers, and -1. The expected results are written out. No production rule is consulted.
- “Unchanged” compares every field of every retained outbox row, failure episode, repair receipt and audit entry before and after the call. PostgreSQL also compares row versions, so a rewrite with equal values fails.
- Each refusal is followed by one legal mark. The spent handle then repeats marks for 1, 3, 4, 0, 2 and 999 and attempts a release.
- An accepted mark changes no other outbox row. Another obligation of the same instance or DAG run is then claimed on its first attempt and settled, so a settlement neither loses nor consumes its wake. Replacement of addressed DAG notices and continuation grouping belong to task 3.3.
- A retry charges one failure on an event claim and none on other kinds. An expired attempt charges none and sets no retry time. A typed event becomes claimable exactly one second after its failure. These cases hold the provider clock still.
- Direct generation-zero cases run with no worker grant. A supplied obsolete incarnation is refused. A different writer or destination is irrelevant at generation zero.
- Redrive cases separately omit the grant, change the writer, destination or incarnation, and submit the attempt from the earlier generation. A matching grant alone is refused until the redriven attempt has entered its destination.
- Zero, negative, future, expired and replaced attempts, missing entry proof, the failure limit, materialization failure, poison detail, release and cancellation cover valid and undefined targets where a target applies.

An explicit poison mark for a workflow event without a code records `dispatch-failed` on InMemory and SQL Server and `publication-retry-limit` on PostgreSQL. The difference predates this change and is outside its contract. The matrix does not assert that code.

Expiry in this matrix uses the provider test clock. Real lock waits against the database clock belong to task 3.3.
