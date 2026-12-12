# P01 — native interruption after staging, before COMMIT

Design source: `3980eaf793716f92a956f9c1651d0cd71dc4200f`.
Status: prospective executable design, pending exact Astra 6.2 review.
No product defect or native execution is asserted by this document.

## Question and requirement

The owning persistence contract requires all effects of an accepted transition
to commit atomically or none. Test the provider's actual transaction boundaries
when the database interrupts its writer after selected mutations have been
staged. An early expected-version failure, killed application after a commit,
or a decorator throwing before calling the provider is insufficient.

Do not add exactly-once semantics to ProviderCommitBatch. This case establishes
a definite aborted transaction before retry; P02 deals with uncertain outcomes.
Do not require atomicity between independent workflow and governance commits.

## Exact initial matrix

| Provider/domain | Observed late cut | Required committed frame |
| --- | --- | --- |
| PostgreSQL workflow | Existing before-commit hook after all selected writes. Identify tagged native backend and live transaction, then terminate that backend from a separate controller. | Original head/journal, checkpoint, global start/inbox bindings and route revisions, outbox, projection, timers and canary remain unchanged. |
| SQL Server workflow | Fixture-owned AFTER selected workflow document write waits on a controller-owned lock. Independently identify the tagged writer, transaction and actual blocker before KILL. | Original complete workflow document/version and separate canary; parse the selected logical records as well as raw bytes. |
| PostgreSQL DAG | AFTER selected candidate addressed outbox write in a valid fenced advancement, after DAG head/checkpoint/events/receipt/nodes were staged; controller lock provides a native wait before backend termination. | Exact prior DAG head/checkpoint, events, nodes, operation receipts, requests/lease, subscriptions/notices, workflow outbox and canary. |
| SQL Server DAG | AFTER workflow outbox document save in the shared DAG transaction; independent waiter/blocker proof before KILL. | Both relational DAG rows and the workflow outbox document, including fence/request state and canary. |
| PostgreSQL governance | AFTER target governance-head UPDATE, after the selected nonempty consecutive records were inserted; native barrier and backend termination. | Exact durable G/history/payload/checksum plus unchanged guarded workflow W and unrelated partition/canary. |
| SQL Server governance | AFTER selected resource-governance document write, with valid guarded workflow W; native barrier and KILL. | Exact governance document/G/history, unchanged guarded workflow W and unrelated state/canary. |

These are six compiled rows (or equivalent exact separated native selections).
Provider-specific setup may differ; none receives credit for the other's cut.
Pure logical refusal/hook controls and existing true late DAG collision rows are
separate flanks with their actual semantics, not relabeled database interruptions.

## Execution schedule and independent observations

1. Initialize an owned disposable provider schema/database. Seed a committed
   baseline and unrelated canary. Build a valid nonempty intended transition with
   fixed distinct record IDs, content and next versions. Prove the same transition
   succeeds without the fault in a separate healthy flank or subsequent retry.
2. Use a unique application/session tag and keyed fixture barrier. Arm only the
   selected domain/transition; no sleeps select the schedule. Before the baseline
   of a DAG advancement, acquire its real owner/lease/fence and subscribe a real
   observer. Hold the existing controllable transaction clock at a legal instant
   throughout the barrier/failure/retry so its five-second lease remains valid.
3. Capture the complete **committed** scoped frame from an independent reader.
   Do not read the writer's mutable in-memory state as the expected result. Raw
   scoped table/document bytes and typed port views have distinct roles. Ignore
   database sequence/identity allocator gaps, whose rollback is not promised.
4. Start the actual provider operation. The native controller must identify the
   exact tagged backend/SPID, active transaction and selected staged wait. For
   trigger barriers, verify actual native blocker/waiter relations. The PG hook
   context must match the exact stream/versions and selected write counts; its
   code position and live transaction remain explicit. No inference from only a
   TaskCompletionSource or a timeout constitutes native staging evidence.
5. Terminate only that owned native database session from the independent control
   connection, record the server's acknowledgement and wait for termination. For
   PG's managed before-commit hook, explicitly release its gate after termination
   so the real client reaches CommitAsync and observes failure; also release it
   in finally. SQL must finish its rollback/release native locks before the cold
   comparison. Require the real provider call's non-success; do not cancel the
   caller as a substitute.
   Retain native exception/diagnostic identity, separating it from stale CAS or
   an injected application IOException. Join the call; no detached child earns
   completion credit.
6. Open a new provider/connection and compare the complete selected committed
   frame to the baseline. There must be no new committed head/fact, changed
   checkpoint/binding/route/projection/timer/notice, or loss of canary. Explicit
   component comparisons accompany a normalized raw-frame hash so the comparison
   cannot silently omit the final write.
7. Disarm the barrier and retry the original identities after the abort is proved.
   Require one complete correct transition and original canary. Workflow/DAG W
   advances by its actual fact count; governance G advances by exactly two while
   its guarded W stays unchanged. No record or notice appears twice.
8. In finally, release controller locks, terminate/join owned pending operations,
   restore fixture changes and dispose owned roots/containers. A guard timeout
   reports an inconclusive schedule and cannot satisfy a fault assertion.

## Oracle qualification and regression

Retain existing early CAS conflicts and the true stored-ID DAG collision as
distinct passing controls. Challenge the complete-frame comparer with an actual
selected committed-row mismatch (one component at a time) and require its named
component failure; an events-only comparator must not pass when only a projection,
outbox or operation receipt differs. Do not count a compile error, setup error,
stale fence or unreached barrier as a killed transaction fault.

If the native baseline shows a product defect, save its deterministic failing
row and source first, obtain a bounded repair design review, then repair minimally
and repeat the same row plus affected regressions. If all providers already meet
the contract, close P01 as new executable fault evidence without inventing a fix.

Capture exact compiled identities and Compile ownership, actual launch commands,
joined process exits, all sixteen TRX counters, controlled clock/fence values,
session/blocker/transaction identities, intended write frame, cold before/after
and retry observations, and source byte identities. Qualify this exact new source;
old fault simulations do not receive new native-session credit.

## Model decision

No new TLA+ model is proposed. SQL transaction atomicity is exercised at its native
boundary, not assumed away by a toy atomic action. Existing authority models keep
their separate bounded claims. A repair introducing a new protocol would reopen
that model/design decision before implementation.
