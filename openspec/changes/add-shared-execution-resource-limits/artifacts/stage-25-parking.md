# Stage 2.5 durable resource waits

This checkpoint extends [the admission transaction](stage-24-transaction.md) for the built-in distributed policies in PostgreSQL and experimental SQL Server. The InMemory provider is the shared test model. Public Durable host activation still requires matching worker capabilities and readiness checks in task 2.2. The checkpoint does not enable Durable host-local policies, custom allocation or integration-boundary interception.

## From a full resource to a free worker

A driver proposes two outcomes for the same command, owner, expected stream version and occurrence. The provider locks the budget and the existing authority witnesses before choosing one. A stale version or invalid owner still loses the election.

| Result | Atomic writes | Next action |
| --- | --- | --- |
| Admitted | Existing checkpoint, physical dispatch, permit and start charge, with removal of the exact prior wait | Confirm the exact dispatch before calling the step. |
| Denied | Blocked fiber checkpoint, original attempt coordinates, authority wait and ordered index row | Continue runnable siblings. When none remain, suppress the new immediate continuation, suspend the visit and release the owner. |
| Lost reply | Read the authority under exclusion and match the dispatch or parking request | Reload durable position. A response failure never grants entry. |
| Control or branch retirement | Remove the retired occurrences and advance affected class heads in the same transaction | Ignore stale delivery hints. A previously granted body follows the existing return and expiry protocol. |

The blocked checkpoint carries an opaque wait ID. The authority stores its resource and partition, class, generation, fiber, instruction, operation, ordinal, sequence, reason and next check. A speculative dispatch ID in the request is never an activity receipt. A fresh wait consumes no step deadline, start or business retry. An in-flight attempt retains its absolute deadline. The workflow deadline remains independently discoverable. A sibling checkpoint keeps unrelated wait IDs. A terminal decision or elected stop removes all remaining waits.

## Queue and scheduler

- The existing resource key hashes partition and name. The budget revision assigns increasing queue sequence numbers under exclusion. Rechecking preserves the original sequence.
- Each configured class and the unclassified queue have one indexed first candidate. PostgreSQL uses a lateral lookup and SQL Server uses an ordered seek per class. The coordinator selects the lowest eligible sequence across those candidates, with the existing rotating selection of free rate-eligible logical lanes. A saturated slow class therefore leaves room for regular work.
- Return, cancellation and removal move the next class heads' due times forward under the same transaction. These bounded hints may include a still-blocked class. Every subsequent admission checks eligibility again. Authority-only paths never acquire the budget after the authority lock.
- A local coalesced signal prompts the existing recovery scan after commit. A scheduler-owned timer uses the delay measured by the store and retains up to 256 distinct upcoming checks. It stops with the scheduler. The independent periodic scan uses the existing capability, partition, cursor and worker limits. Neither mechanism can grant capacity.
- The authority retains a fallback recovery time. If the derived row disappears, the next denied recheck recreates it with the same ID and sequence. Preserve both tables and the authority together during backup and recovery. Removing or editing live index rows manually is unsupported.

The Durable meter emits `orca.execution_resource.policy_decisions` with a fixed outcome and `orca.execution_resource.next_check` in seconds. Wait reasons distinguish global capacity, class, window and predecessor. Other outcomes identify admission, stale decisions, renewal or activity uncertainty and a late physical return. A late return may indicate overlap after expiry. It cannot establish settlement of an external transaction. These measurements omit workflow, dispatch, class, partition and resource identifiers.

## Reproduction and limits

Run `dotnet test -c Release --filter FullyQualifiedName~AtomicOrdinaryDispatch` for each of `tests/OrcaCore.ProviderCertification`, `tests/OrcaCore.Providers.PostgreSql.Tests` and `tests/OrcaCore.Providers.SqlServer.Tests`. The relational fixtures use disposable Docker databases. The shared test exercises the existing atomic dispatch cases plus the following paths.

- A slow-class holder, two ordered contenders and an eligible regular job. Lose the parking reply, recheck the same occurrence, remove a derived row on each SQL provider, cancel the older request and verify that a fresh arrival cannot overtake its successor. Recover the final waiter from a coalesced signal with no outbox poll and a one-hour periodic interval.
- A rate-only waiter with a ten-second step timeout and a one-minute window. Observe the exact boundary with a virtual clock. Check the capability-aware one-row page, cursor advancement and exclusion of another partition. Discard local hints and use periodic discovery on a replacement scheduler with ordinary outbox polling disabled.
- Two blocked parallel branches and a free sibling, followed by cancellation and a stale visit.

The measurement listener checks that the decision counter has one outcome dimension from the finite vocabulary. These checks exercise individual decisions. They do not measure fleet-wide queue depth.

Run the separate PostgreSQL `ProtectedTransactionTests` suite for #77. The negative case requires both contested tickets to remain held until verified stop. Ordinary wait or expiry evidence cannot satisfy it.

## Validation record

The Release solution built with zero warnings and errors. Core passed 458 cases, Durable passed 424 and the InMemory owner group passed four. Both Docker providers passed the expanded ordinary dispatch certification. The separate storage reservation groups passed eight PostgreSQL and thirteen SQL Server cases. The infrastructure run passed 330 checks. The full protected transaction run passed 25 cases. After the final runtime edits the focused #77 and verified-stop filter passed all twelve again. Strict OpenSpec validation passed all 65 items and the R01 through R07 input and script pins matched.

The remaining qualification includes sustained mixed-class arrivals with incompatible workers and inactive partitions, forced process exits around the commit, branch loss and generation changes under contention, corrupt or orphaned index entries, live shutdown races, metric cardinality under load and the provider performance budgets. Store rotation and online upgrades remain outside this checkpoint. The fresh schema seals changed. Do not mix versions or discard queue state when rolling back.
