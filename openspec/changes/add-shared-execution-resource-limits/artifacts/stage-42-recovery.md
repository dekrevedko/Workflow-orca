# Dispatch and recovery qualification

## One wake, several eligible pages

A resource signal can coalesce multiple releases. The old scheduler consumed
the signal on its first page. With ordinary polling disabled and the recovery
clock held still, the remaining eligible instances had no further opportunity
until periodic discovery. The failure reproduced on InMemory at `6ebb31c3`.

The [scheduler](../../../../src/OrcaCore.Engine.Durable/Driver/DurableContinuationPump.Scheduler.cs)
now gives a coalesced signal a forward scan starting at the first page. Full
pages continue from the last provider key, without wrapping. Signals during
a pass share a follow-up pass. If an instance still has a visit in flight,
wait for it to finish before requesting a rescan. Ordinary claims alternate
with recovery. Periodic discovery retains its own cursor. The store still
selects eligible owners and authorizes execution.

[CoalescedResourceWakeDrainsEveryEligiblePage](../../../../tests/OrcaCore.ProviderCertification/InstanceOwnerTests.Local.cs)
queues three independent one-start windows and advances a controlled clock
once. The single-worker pump has one slot per page, no polling and no further
clock advances. The test asserts the cursor chain, the exact selected set,
an ownership epoch advance on every instance and return of the worker. The
barrier observes the final empty discovery page without taking any concurrent
authority locks. Shared turns have a one-second limit. A separate drain
allows any expired turn to finish in a fresh window and verifies three
original entries plus three resumed entries, with no remaining waits.

The regression passed on InMemory, PostgreSQL and SQL Server. The Durable
unit run passed 442 tests, and the integration run passed 64 including the
protected workload and its negative controls. This addresses missed pages
only. The throughput and endurance gates remain separate.

## Staged write failures

[AtomicOrdinaryDispatch](../../../../tests/OrcaCore.ProviderCertification/InstanceOwnerTests.cs)
installs one isolated AFTER trigger at a time. Each case requires the exact
provider error marker, removes the trigger and reloads through a second
provider before reusing the original owner and decision. Both the granted
and parked versions reach each cut. A zero-duration visit forces parking
without a timing race.

| Staged write | PostgreSQL | SQL Server |
|---|---|---|
| New resource budget | Insert and subsequent update | Final insert after the key reservation |
| Stream | Event, checkpoint and head | Head, event and checkpoint record |
| Wait index | Insert on the parked path | Insert on the parked path |
| Authority | Update | Update |
| Total injected failures | 13 | 11 |

For all cuts the original owner remained current, with no activity, attempt
or wait. No event, checkpoint, stream head, new budget or indexed wait
survived. The original late constraint failure remains a separate test.
The results cover the cold-key grant and park batches in the certification
fixture. They do not cover every possible command batch, an existing
holder expiring during a write, or process death across commit.
