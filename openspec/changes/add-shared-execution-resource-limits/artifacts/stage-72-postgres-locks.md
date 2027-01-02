# PostgreSQL admission and authority round trips

The original [distributed measurements](stage-72-measurements.md#distributed-four-slot-failure)
missed the timing limits in every pair. Four workflows in flight reached
a median peak of just two concurrent business writes. Statement data
identified time waiting for the shared budget and reading owners while
holding that budget. The release comparison still needs to be repeated
on a new feed.

## What changed

1. Send cold-key insertion and the locked budget read as distinct
   statements in one PostgreSQL request. Under READ COMMITTED the read
   gets a new snapshot after the unique conflict resolves.
2. Use the sorted array of required authority IDs and its ordinal
   positions for a single ordered locking read. Require each exact
   instance, payload and store incarnation. No witness may be initialized
   by that read. Get the queue heads in a following statement. Sample the
   dispatch election clock after all locks and heads, with no time query
   for each witness.
3. In the general PostgreSQL authority path, send insertion, the locked
   row read and the time query in order. Only the caller that actually
   inserted a row can initialize an empty payload. Initialization still
   completes before the effective time sample. Keep the provider clock
   in a separate statement after the lock. Test overrides still run
   after the read. The SQL Server reservation and time sequence is
   unchanged.

All operations remain in the existing transactions. There is no new
schema, renewal timer, policy change or caller-visible API. The change
reduces client/database exchanges. It does not skip the transactional
writes or remove post-return discovery.

## Negative controls and pilots

- The expired-holder regression counted three clock calls on the old
  PostgreSQL path for two locked owners. The new path requires one.
- The [blocked renewal control](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlTimerSchedulerCertificationTests.cs)
  holds a real row lock until PostgreSQL reports the second connection
  waiting behind it. The returned provider time must be at least the
  time of that observation. A transaction-start timestamp substitution
  failed this assertion. The post-lock timestamp passed.
- Candidate-only diagnostics ran 2,400 jobs each. The first change to
  budget and witness reads measured 110.27 ms at p95. An intermediate
  run with the general authority insert and lock batched used a
  four-processor setting inherited from the build and is excluded.
  The complete version restored the six-processor setting and recorded
  37.79 jobs/s and 97.48 ms at p95. These short runs are diagnostic.
  Each used a separate database and reconciled 2,400 business writes.

The focused run passed 33 cases on each relational provider, including
the atomic rollback matrix, clock and confirmation schedules, resource
parking and worker loss. The three unit projects passed 1,657 cases.
The first distributed campaign and its failure record remain unchanged.
A pilot does not close the timing gate.

## Election and final writes

The [three-host profile](stage-72-09386a7c.md) still missed the p95
limit after the first improvement. [Empty-queue detection](stage-42-recovery.md#empty-queues-and-already-due-heads)
removed unnecessary recovery scans. A separate change removes two
round trips while holding the PostgreSQL budget lock.

- The provider sends the ordered owner read, optional queue-head read
  and separate election time statement together. It must receive the
  expected IDs, store incarnation, queue results and clock in order.
- The budget and current authority are updated in the same request, in
  that order. Each predicate is a primary-key equality. Two affected
  rows are mandatory. Expired witness updates still precede this pair
  and competing waiters are still notified only after commit.
- SQL Server writes the budget and owner separately under the existing
  reservations. Both providers save the owner exactly once.

The three-host diagnostic completed 10,000 writes with p95 105.12 ms.
The associated targeted runs passed 24 InMemory, 48 PostgreSQL and
46 SQL Server tests. All 1,657 unit tests passed. The first broad
integration run passed 431 of 432. The #101 observation failure needs
its own correction and rerun. Retain the separate timing campaign as
the verdict on performance.
