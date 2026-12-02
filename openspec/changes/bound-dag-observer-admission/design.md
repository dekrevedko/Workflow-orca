## Context

Each `WaitForChangeAsync` invocation currently creates a new provider subscription. Public DAG
terminal waits and the internal child wait both use that method. The lease lasts at most thirty
seconds and renews every eight seconds. The first-usable-wake rule limits live notices per
subscription. The current PostgreSQL optimization removes redundant UPDATEs and leaves initial
notification fan-out proportional to subscription count.

## Goals

Bound cross-host fan-out, keep large same-host waiter populations usable and preserve the current
run and child authority checks. Qualify PostgreSQL and experimental SQL Server with the same
semantic contract and report performance for each provider separately.

## Decisions

### Share local waits before provider admission

Key a shared observation by run ID and observed stream version in the current host boot. A
provider subscription belongs to that observation, with its own lifetime token independent of
the first caller. Individual callers wait with their own tokens. Only the last departure cancels
the worker and initiates cleanup. Keep the entry until cleanup finishes so a replacement for the
same key cannot enter while the old subscription is draining. Scope every wake and unsubscribe
to the physical subscription identity. A caller arriving after the shared read completes starts
a new observation after cleanup. Existing callers may take the result they joined in time to see.

An authoritative read determines the result of each public terminal wait. The existing public
facade projects a detached snapshot for each caller. Sharing steady subscriptions leaves room
for separate initial reads and per-caller projection work. Measure that burst separately.

### Enforce the limit within the run's existing transaction

Use 64 live subscriptions per run, across hosts. Count against the provider's effective run time.
At the committed head, renew a live, matching registration even when the limit is reached. An
expired registration competes for a new slot. A behind-head request returns the current head
before capacity evaluation. Identity conflicts and ahead-of-head cursors remain invalid.

At capacity the provider returns `CapacityExceeded`. An authorized public waiter gets
`DagObserverCapacityException` carrying its run ID and the limit after one authoritative recheck
of terminal or integrity-fault state. The application can retry or attach to a shared local
observation when one is available. Caller cancellation remains independent. No public
subscription waits or polls for a slot.

The same result contract applies if a host pauses long enough to lose its lease and another
registration fills its slot. Denied renewal completes the shared observation after one
authoritative read. Pending public peers receive the capacity exception and child peers enter
the child-only recheck. Cleanup addresses the old subscription identity.

Internal child observation retains its local commit signal. On capacity only, it uses a
cancellation-aware shared authoritative run recheck with jittered backoff. Keep the recheck
separate from the notification task so a public waiter cannot share a poll. Preserve the existing
exact child observation on wake. Use a 250 ms initial delay and a 2 second upper bound per host
and run during repeated denial. An admitted subscription returns to ordinary notification-driven
operation.

A host-only limit would leave fan-out unbounded across hosts. A provider limit alone would
turn ordinary same-host co-observers into competing admissions. A second broker or asynchronous
fan-out table would add delivery and recovery machinery before the current model is qualified.

### Isolate expiry and forensic history from append work

Ordinary relational mutations load live registrations at the effective run clock and any exact
registration whose identity the current operation must verify. Expired rows cannot contribute
to generated notice work or use a live slot. Maintenance scans a bounded stable page per pass
and advances past rows protected by a claim or poison evidence, so later eligible rows still
get a turn. Re-read authoritative expiry, identity and outbox state under the existing locks
before deleting. Preserve the current first-usable claim rules. Apply the same expiry and
admission semantics to in-memory store operations.

## Evidence and working budget

The disposable probe used the provider's public port and the existing observer benchmark
harness. PostgreSQL and SQL Server each admitted one of two independent stores racing for
the last slot, renewed the winner, isolated another run and admitted a new observer after
expiry. Both same-host cases kept 2,048 waits on one physical slot and preserved local
cancellation. The final caller also released its slot before a new observer registered.

| Provider | Population | Repeated append p95 A / B | First append p95 A / B | Terminal append plus claim and read p95 A / B |
| --- | ---: | ---: | ---: | ---: |
| PostgreSQL | 64 | 55.0 / 52.7 ms | 84.8 / 80.6 ms | 22.5 / 21.2 ms |
| SQL Server | 64 | 155.4 / 179.6 ms | 1,844.3 / 1,011.7 ms | 1,469.7 / 123.1 ms |

Each cohort used 20 repeated appends, 12 first appends and 11 terminal pairs per provider
with one local writer per test. The second cohort reversed provider order. PostgreSQL stays below
the exploratory 250 ms target. SQL Server still showed long tails. Qualification will include
multiple hosts with slow, disconnected and expired observers. Preserve the existing experimental
SQL Server status. These local observations define a working test budget and leave deployment
latency and global host capacity outside the promise.

Use the [uncapped 1/10/100/1,000 cohorts](../../../tools/measure-observer-cost/results/postgresql-promotion/qualification.md)
to show how fan-out changes. Continue measuring time inside the run transaction and produced
outbox rows alongside elapsed latency. Include a paused subscriber that renews, and a restarted
recipient that registers and reads the authoritative head. With eleven terminal pairs per cohort,
the p95 is the largest measured pair.

## Rollout

Use a coordinated prerelease rollout with all participating hosts on the same version. Stop old
observer hosts and let their subscription leases expire before enabling capped admission on an
existing test database. Fresh deployments enforce the limit immediately. Record the exact canonical
successor chain after `bound-runtime-observation` and `retain-first-usable-dag-wake` as
applicable before modifying the shared declarations.
