# Settlement enforcement

`MarkAsync` now accepts only `Dispatched`, `Retryable` and `Poisoned`. [One rule](../../../../src/OrcaCore.Provider.Abstractions/OutboxStoreRules.cs) decides this for the three providers. The reusable test store states the same three values itself, because it must not depend on the code it helps to test. The port's method signature is unchanged; its documentation now describes the outcomes and the refusal.

| Path | Where the target is checked |
|---|---|
| InMemory, SQL Server | After the current attempt is confirmed live and before entry proof, failure accounting or any write |
| PostgreSQL workflow events | At the existing check in the recovery settlement, which now uses the shared rule |
| PostgreSQL other kinds | Inside the existing settlement statement, after the row lock and the clock sample |

An attempt that has expired is still retired when the requested target is refused. A refused target on a live attempt writes nothing. No path reads the row in advance.

## Results

| Store | Cases | Failed |
|---|---:|---:|
| InMemory and reusable test store | 152 | 0 |
| PostgreSQL | 161 | 0 |
| SQL Server | 160 | 0 |

All 103 cases that failed in the [regression baseline](regression-baseline.md) pass, with their assertions unchanged. The PostgreSQL evidence text now ends each row with its version, so row order no longer depends on the version and a test can compare the retained values without it. It covers the same fields.

The added cases cover the remaining obligations:

- **Lock waits and expiry.** Another session holds the row while a settlement waits for it. The wait and the expiry are confirmed from the database, using its own clock with no provider test clock installed. Valid and undefined targets are both refused and both retire the attempt. Only after that commit does the test move the provider clock back into the original lease. The spent attempt stays refused, and the next claim is attempt 2 and settles.
- **Live waits.** An attempt that is still live after the wait settles normally, and a refused target still changes nothing.
- **Lost replies and replacement.** A second host opened over the same store sees the same attempt. Repeating a refused target changes nothing. A legal outcome settles once. A lost retry reply charges the failure limit once.
- **Continuations.** A refused mark does not release the next continuation of the same instance, in single and grouped claims. The accepted mark releases it on its first attempt.
- **Addressed DAG notices.** A refused mark keeps the notice with its recipient. After the accepted mark, the next run change produces one new notice for the same recipient.
- **Round trips.** PostgreSQL sends the same two command texts for a refused and an accepted ordinary settlement. The second is the same single statement as before with one added parameter and predicate, and it always clears the lease because no accepted outcome keeps a claim.

InMemory has no database clock or competing session. Its replacement host is reconstructed over the surviving store.

## Negative controls

Each control changes one check in a separate copy of the source, which also contained the section 4 cleanup guards. The first two run `RefusedTargetKeepsTheLiveAttempt`. The third runs `OnlyTheCurrentLiveAttemptSettles` and, on the databases, `DatabaseClockRetiresAnAttemptThatExpiresWhileBlocked`.

| Control | InMemory | PostgreSQL | SQL Server |
|---|---:|---:|---:|
| Accept every target | 42 of 49 fail | 28 of 49 fail | 42 of 49 fail |
| Accept `Claimed` (InMemory, SQL Server) or drop the workflow-event check (PostgreSQL) | 6 of 49 fail | 14 of 49 fail | 6 of 49 fail |
| Refuse before looking at the attempt, so expiry never retires it | 6 of 12 fail | 10 of 20 fail | 10 of 20 fail |

The first PostgreSQL control removes only the ordinary check. The second removes only the workflow-event check. Together they fail for all 42 refused cases.

The guard inventories and source digests that pin these files are not updated at this checkpoint, so their guards fail until section 4 updates them. The wider provider suites also belong to section 4.
