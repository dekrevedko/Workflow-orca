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

## Reclamation of an expired holder

The same trigger matrix also runs against an existing budget. At time zero
a worker holds one slot and spends the first of two starts in a minute.
The next owner has a distinct instance and becomes eligible exactly at the
30-second activity horizon. This time each attempt must update the
existing budget. It must also mark the previous owner's authority expired
in the same commit, even if the new visit parks before entry.

For each grant and each park, interrupt the budget update, the stream
head, event, checkpoint and **both** authority writes individually. Also
interrupt wait insertion for the park. The injector distinguishes the
incumbent's row from the successor's by instance ID. An independent
connection compares the incumbent payload and budget to their entire
pre-transaction values after each failure. No candidate activity,
stream or wait may survive. Then retry the same successor without a
fault. Only that commit can mark the old activity expired and residual.
Returning the new slot cannot restore either rate charge. A third start
must wait until the first charge ages out at 60 seconds.

All 13 additional cuts passed on each store. This makes 26 staged
failures on PostgreSQL and 24 on SQL Server for these two batch shapes.
The matrix still requires separate cancellation, wake and cleanup
schedules. A database exception and an actual process exit exercise
different boundaries.

## PostgreSQL recovery selection

A Durable orders run on PostgreSQL 17.10 grew progressively slower. The
worker discovery plan evaluated the activation, deadline and activity
predicates against old rows before checking whether they were due.
The two diagnostic runs were stopped after recording
3,479 and 1,922 postings respectively. Neither run qualifies as a pass.

The [worker query](../../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.Workers.cs)
uses a CASE expression to guard the JSON work with the existing authority
and ordinary wait due predicates. Key order, partitions, compatibility,
recovery exceptions, limits and skip-locked ownership remain unchanged.
This still scans keys. It avoids expanding the payload of unrelated history.

| Diagnostic fixture | Activity expansions before / after | Execution time before / after |
|---|---|---|
| Before coalesced page fix | 3,456 / 4 | 1,199.516 / 5.100 ms |
| With coalesced page fix | 1,881 / 4 | 687.707 / 4.947 ms |

These were successive four-row EXPLAIN ANALYZE probes during live writes.
They used the orders partition, its execution keys, empty reader and
settlement sets and the current store incarnation. Results illustrate
the query plan only. Throughput, host overhead and release comparisons
require the matched campaign.

[WorkerRecoveryDoesNotDecodeUnrelatedHistory](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlTimerSchedulerCertificationTests.cs)
uses 1,024 future or undated rows whose activity would fail expansion.
The original worker query raised PostgreSQL error 22023 before reaching
the eligible row. The revised query returns that row only to a compatible
worker. Marking a malformed row due still raises 22023. The regression
and 14 other PostgreSQL selection and dispatch checks passed.

## PostgreSQL continuation claims

Even after guarding recovery discovery, the orders workload accumulated
pending continuation records. PostgreSQL built a hash of all compatible
authorities before ranking the requested streams. A diagnostic claim
selection on PostgreSQL 17.10 expanded 3,659 authority records in 247 ms.
A later probe with the adjusted selection took 19 ms and made five indexed
authority lookups. Both probes stopped before the outbox update. Incoming
work varied between the probes, so these are plan diagnostics only.

A worker requesting only continuations now ranks the eligible row keys
first. Activation is common to the entire stream in the statement snapshot.
The [claim query](../../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.ContinuationClaims.cs)
checks it on the ordered head before the limit and again on extras. It
retains the advisory lock, live-claim exclusion, base-row recheck, skipped
locked heads, turn ordering and per-instance limit. A mixed selector still
checks the appropriate capability for each record before ranking.

[GroupedContinuations_OnlyInspectCandidateActivations](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlWorkerSelectionTests.cs)
forces the previous hash plan on a small database. A view instruments one
dormant payload while preserving the generated activation fields. The old
claim read the unrelated payload and failed with 22P02. The new claim
returned the expected first record and skipped that entire stream while
the claim remained live. All 14 selected PostgreSQL checks passed, including
mismatched targets, locked heads, legacy repair and worker selection.

## Worker death after the grant commits

[WorkerLoss](../../../../tests/OrcaCore.ProviderCertification/OwnerProcessCertification.Controller.cs)
adds two process schedules, `AfterOrdinaryCommit` for one concurrent
operation plus one start per three minutes, and `AfterRateOnlyCommit` for
the same start limit alone. The worker pauses after a real successful append
and before handing the response to the engine. The controller kills the
process and verifies no entry, then advances only the fixture's authority
clock by 90 seconds. A new owner can recover the workflow but must park for
the rest of the rate window. No external submission is allowed.

After window expiry, discovery alone drives recovery. Both schedules check
the same logical attempt across two distinct dispatch IDs and worker boots,
one entry in the replacement process, one submission, a single effect and
one terminal result. The stale grant cannot confirm entry. Only the combined
policy has an active permit to reclaim. Neither schedule refunds a start.

Both schedules passed on PostgreSQL and SQL Server, as did the existing
before and after parking process cuts on each provider. These are real
process exits with controlled recovery time. They do not measure outage
duration or qualify endurance.

## Worker death across return and wake-up

The worker process occupies the only slot. Another workflow on the
controller host parks, with no attempt or activity charge for the waiter.
The store clock stays at the same instant in both processes while the
holder returns. The test verifies that discovery cannot see the waiter
before the return and kills the worker at one of two barriers.

| Cut | What the controller sees on its first independent scan |
|---|---|
| `BeforeResourceReturn` | The open transaction rolled back. No receipt or early wake survived. The waiter remains ineligible one microsecond before expiry and becomes eligible at the original 30-second horizon. |
| `AfterResourceReturn` | The return and due mark committed before the reply reached the runtime. The waiter is immediately eligible without a signal, clock advance or explicit drive. |

The [controller](../../../../tests/OrcaCore.ProviderCertification/OwnerProcessCertification.Controller.cs)
runs the recovery pump and checks one waiter entry at attempt one.
It also recovers the interrupted holder. The old body returned before
its result was published, so this workload observes two physical entries
for the holder and one logical operation. Both workflows publish one
completed terminal event each and keep no waits. The fixture counts
entries without performing external writes. Applications still need
idempotency for a retried effect.

Both cuts passed on PostgreSQL and SQL Server. The clock and process
barriers decide eligibility. Wall-clock time bounds the test only.

## Cancellation, return and FIFO wake rollback

[VerifyWaitWritersAsync](../../../../tests/OrcaCore.ProviderCertification/InstanceOwnerTests.Resources.cs)
freezes provider time with one active holder and two future-due waiters
on the same key. Each failure has a distinct trigger marker. A separate
connection must observe identical authority payloads for all three
instances and identical sequence and due values for both indexed waits.

| Transaction | Aborted writes |
|---|---|
| Physical return | Holder receipt, then due mark on the oldest waiter |
| Cancel oldest | Cancellation authority, deleted wait, then due mark on its successor |

After rollback, a real cancellation retires the head. A repeated cancellation
cannot acquire another live control grant. The original test incorrectly
expected a second grant and failed on PostgreSQL. The corrected assertion
requires rejection of the second owner. The successor is due, rechecks
the occupied slot, keeps its sequence and parks again. A real return makes
the successor due again. It enters, returns and the fixture checks for
orphaned wait rows.

Both providers passed all five additional aborts and the earlier cold
and reclamation schedules in the same test. The staged failure counts
are now 31 PostgreSQL and 29 SQL Server. These checks use store
transactions. They complement the process cuts above.

## Interrupted repair of stale queue entries

After the first cancellation, restore its obsolete index row twice. The
first row references an authority that exists without the canceled wait.
The second references an absent authority. Both rows sort before a real
due successor. Each isolated delete trigger must abort the repair and
leave both indexed entries intact. A fresh scan through another provider
must remove the stale row and report the surviving instance. Its stored
authority, queue position and due time must be unchanged.

Both stores passed both cases, the subsequent recheck, the real physical
return and the final grant. With these two repair failures the totals
are 33 for PostgreSQL and 31 for SQL Server. A locked row is a separate
case from an absent one. The fixture deliberately creates no production
migration or repair command.

## Losing a branch and replacing a generation

The certification fixture parks two independent occurrences on the same
workflow. Each has an occupied resource and a separate waiting follower.
A branch decision keeps the second occurrence. A later generation change
must discard it even if the supplied retention list still contains that
wait ID. This exercises the store contract directly using synthetic
checkpoints.

Abort each transition twice, first on deletion of the retired wait, then
when marking its successor due. Independent reads must see the old
checkpoint version, no new events, the original authority payload and
the same two FIFO positions. Retry the original batch and reject a stale
replay. After the branch transition, only its follower becomes due. The
other wait remains unchanged until generation replacement. At the end
there are no retained waits on the original authority or orphaned rows
left by the fixture.

Both providers passed these four additional aborts each. The cumulative
staged-write counts are 37 for PostgreSQL and 35 for SQL Server. The
fixtures do not establish sustained fairness under incompatible workers
or prove every stop, deadline and clock-fault interleaving.

## Empty queues and already-due heads

The first three-host profile reported 9,692 worker discovery queries in
one 10,000-job run. They returned four rows combined. A regression on
the original runtime reproduced a scheduler signal after a physical
return with no registered waiter.

[OrdinaryRelease](../../../../src/OrcaCore.Provider.Abstractions/OrdinaryWaiting.cs)
carries the outcome of the head lookup through the same transaction
as the physical receipt. The execution owner reads that outcome only
after the store returns successfully. The signal is suppressed when
the provider finds no head on any released resource. An unknown result
retains the signal. A head that is already due also needs a hint. Only
counting updated rows would miss that case.

The negative and already-due cases passed on all three stores. A focused
run passed 35 cases on each relational provider, including lost return
responses and process exits. The candidate-only three-host diagnostic
recorded 159 worker discovery queries, 10,000 writes, 37.27 jobs/s and
108.78 ms p95. Removing these empty scans reduced background work but
did not by itself demonstrate a passing latency result.
