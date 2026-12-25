# Historical states and cleanup

Earlier versions could store any requested value as an outbox state. Those rows prove neither delivery nor failure. Cleanup now treats every value that it does not recognize as unresolved evidence.

| Path | Rule |
|---|---|
| Instance inspection, archive and purge | Only `Dispatched` and `Poisoned` rows are closed. Any other state reports `PendingOutboxDispatch` unless an earlier blocker applies. Archive and purge check again in their own transaction. |
| DAG unsubscribe and expiry pruning | A notice may be deleted when it is `Pending`, `Retryable`, `Dispatched` or an expired `Claimed`. One poisoned, live or unrecognized notice keeps every notice of the same run, subscription and recipient, and the subscription. |

PostgreSQL compares the stored names exactly, in cleanup and wherever settlement, send entry, repair or a snapshot reads a state. A number, a different spelling or a list of names can parse as a valid enum value, so parsing would hide the evidence. Such text now reads as `-1`, which is never a defined state. SQL Server and InMemory compare the decoded value. A SQL Server row whose payload and index columns disagree still fails as an integrity error and nothing is deleted.

## Fixtures and results

No supported operation can create these rows now, so each fixture writes the stored form directly. SQL Server fixtures change the payload and its index columns together, as the earlier provider did.

| Store | Cases | Failed |
|---|---:|---:|
| InMemory | 86 | 0 |
| PostgreSQL | 137 | 0 |
| SQL Server | 89 | 0 |

- **Inspection to purge.** An instance is inspected as clean, then a row changes to 5, 999 or -1. Archive and purge are rejected with the blocker and change nothing. An unrelated instance is purged between the attempts. After the exact row is reconciled, the instance purges normally.
- **Precedence.** An active instance and a claimed row are still reported first. Poison does not hide an unrecognized row. Every defined state keeps the blocker it had.
- **Reopen.** A new host reads the raw state, claims a healthy row of the same kind and settles it. It never claims the unrecognized row.
- **Own attempt.** Seven claim shapes get an unrecognized state while their claim is live, after it expires, and after a release clears it. The handle that owns the attempt then tries every target, poison, release and send entry. All are refused and nothing changes, so only the state can be the reason. PostgreSQL repeats this with text that parses as `Claimed`, for custom, untyped, entered and waiting rows.
- **Repair.** A poisoned publication changes to an unrecognized state. Redrive returns `Conflict`, and the row and its open episode stay as they were. PostgreSQL also covers text that parses as `Poisoned`.
- **DAG groups.** The unrecognized notice can be the delivered or the waiting member. Repeated unsubscribe, logical expiry and full prune cycles keep the group byte for byte. The run keeps progressing for a live peer. The former recipient gets no new notice, but can still claim its own healthy notice that was already waiting. The group is removed once it is reconciled.
- **Capacity.** With a retained group, a run still admits all 64 live subscriptions and refuses the 65th.
- **Paging.** Retained groups sit at the first, a middle and the last position of the scan. The first host stops partway and a replacement finishes with pages of one and two. Only healthy groups are removed. Pruning resumes for the others after reconciliation.
- **Inventory.** The PostgreSQL and SQL Server queries are read from the [operator guide](../../../../docs/developers/outbox-inventory.md) and run as printed, PostgreSQL in a read-only transaction. They list exactly the unrecognized rows and no payload, with the stored attempt and generation. The InMemory test repeats the guide's debugger expression through reflection. It does not read the guide.
- **Released stores.** The two queries for 1.0.0-rc.1 were run once by hand. A build of that tag created each store and wrote four defined states and 5, 999 and -1 through its own `MarkAsync`. Each query listed exactly the three unrecognized rows. No permanent test covers them.

The guide also covers recovery, compatibility and rollback. The [host guide](../../../../docs/durable-driver-lane-host.md) tells authors of custom providers and callers which outcomes are accepted.

## Negative controls

Each control changes one rule in a separate copy of this candidate's source and tests. The second, third and fourth restore the earlier rule. The first and fifth introduce a mistake that this change never had.

| Control | InMemory | PostgreSQL | SQL Server |
|---|---:|---:|---:|
| Let the matching attempt settle, or enter a send, from an undefined state | 28 of 41 fail | 80 of 85 fail | 28 of 41 fail |
| Accept any PostgreSQL text that parses as a state | n/a | 35 of 85 fail | n/a |
| Block maintenance only for `Pending` and `Retryable` | 13 of 17 fail | 13 of 17 fail | 13 of 17 fail |
| Keep a notice group only for poison or a live claim | 6 of 6 fail | 6 of 6 fail | 6 of 6 fail |
| Keep the unrecognized notice but delete its siblings | 5 of 6 fail | 6 of 6 fail | 6 of 6 fail |

## Inventories

The nine new test sources add 34 declarations to the test inventory. Package source digests, the R04 to R07 inputs, the ownership successors and their script pins were regenerated from this tree. No expected result of an existing test changed.
