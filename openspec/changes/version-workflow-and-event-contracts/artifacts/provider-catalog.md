# Provider catalog qualification

## Scope and results

Local Release run on 2026-12-19 with SDK 10.0.403, PostgreSQL 17 Alpine and SQL Server 2022 on Docker Desktop. The candidate was the working tree based on 9ee9ec1d during catalog implementation. Measurements below used the plan, manifest and digest record after removing redundant per-definition binds on staged registration. Changes to that representation, the migration or registration paths can change the costs. These runs do not expand the provider support matrix.

| Filter | Passed | Evidence |
|---|---:|---|
| ContractCatalog, excluding the wait-append tests below | 4 | InMemory and both databases. Two roots contend over overlapping batches in opposite order. Only the winning rows survive. Conflicts report the original index. Tests cover long and case-distinct keys, embedded zeroes, repeated coordinates, a forced digest lookup mismatch, and exact retry after the client discards a committed reply. |
| WaitContract_IsPublishedOnlyWithTheWinningAppend | 3 | InMemory and both databases. A stale grant, wrong stream version and wrong event coordinate each leave no binding. Conflicting appends on independent streams elect one schema. The losing stream accepts an exact retry with the winning schema. |
| InitializationFaultTests | 5 | PostgreSQL journal creation and first migration, SQL Server migration lock, altered journal digest and healthy recovery on both databases. All five native captures also passed the Python initialization validator. |
| StartOrDeliverInbox_UsesAtomicInputBoundIntentOwnership | 3 | InMemory, PostgreSQL and SQL Server. |
| DefinitionContractTests and DefinitionOwnershipTests | 9 | Both engines locally plus PostgreSQL cross-host registration. All three [same-plan swaps](role-swap-baseline.md) returned a conflict before the second worker obtained a handle. An exact registration reopened the original terminal state and output. |

In both databases a failing `AFTER INSERT` trigger on the catalog aborted a wait append. A second root verified the absence of the binding, stream events and checkpoint before retrying. The provider locks the store incarnation before instance authority when appending a newly resolved wait schema. These first registrations serialize with other catalog writes. Ordinary waits with an installed local reader avoid this write path.

The two fresh PostgreSQL schema captures added only `orcacore_start_idempotency.contract_digest` to the preceding input-schema catalog. The native validator recomputes both the manifest and root input digests and checks them against the original and recovered start records.

The database catalog tests rotate the store incarnation while no execution authority is active. Both old roots refuse subsequent catalog access, including an empty bind. A rebuilt provider sees the retained immutable binding and rejects an incompatible replacement. The reply-loss test injects a client exception after a successful commit. It does not sever the database connection during commit.

## PostgreSQL drain and restore exercise

1. Run the prior execution-owner binaries from 15b42f9e in an isolated legacy schema under a dedicated login. Start a single integer workflow with input 41 and key `cutover`. Check one completed checkpoint and zero undispatched outbox rows **before** stopping the worker. A control that stopped immediately upon terminal output left three undelivered rows.
2. Disable login for the legacy writer and terminate its remaining sessions. A fresh connection as the old writer failed with SQLSTATE 28000. Provision a separate schema and role for the candidate. Register 32 workflows without accepting any starts and verify that its event table is empty.
3. Rehearse pre-acceptance rollback. Fence the candidate role the same way and verify SQLSTATE 28000. Re-enable the original role and run the prior binaries again with the original key. Both runs returned instance `01a29178-5d2e-79a0-a3f4-0f3096016864`, state 41 and output 42. Fence the old writer again.
4. Stop the candidate host, retain its old registry as a stale probe, rename the quiescent candidate schema as the snapshot, and initialize a fresh schema under the original name. Copy only the 32 pre-acceptance catalog records. The incarnation changed from `4cc202f3-0c75-452b-b748-f83a6fc50a9f` to `eea5ea23-b9cd-4a8f-802e-00b49cc6f315`. The stale registry refused a new registration.
5. Build a new host and register the original catalog. A changed state type conflicted. The first new acceptance completed as `01a29178-6fe0-72f1-9ddf-50fd36eb0dd1`, state 41 and output 42. The historical checkpoint remained in the legacy schema.

This exercises catalog recovery before acceptance. It does not migrate in-flight work or rekey active owner rows. Keep compatible historical readers and roll forward after acceptance unless a separate migration has been verified.

## Storage and startup sample

The disposable PostgreSQL exercise summed the byte lengths of the key, digest and canonical record and read `pg_total_relation_size` of the binding table. Each sampled definition had one integer input, state and output, no events and a version of one. Each binding used 90 key bytes, 32 digest bytes and 910 canonical bytes.

| Rows | Logical bytes | Table plus indexes in bytes |
|---:|---:|---:|
| 0 | 0 | 16,384 |
| 1 | 1,032 | 32,768 |
| 32 | 33,024 | 90,112 |

A stopwatch around `IHost.StartAsync` excluded container startup, definition construction and host building. Fresh initialization with no definitions took 356.5 ms. After populating the 32 rows, alternate an empty worker and a worker staging all 32 against the same schema, stopping each before the next begins.

| Staged definitions | Trial 1 in ms | Trial 2 in ms | Trial 3 in ms | Median in ms |
|---:|---:|---:|---:|---:|
| 0 | 45.9 | 48.5 | 43.2 | 45.9 |
| 32 | 86.6 | 72.1 | 62.4 | 72.1 |

These are three local observations per configuration on a shared machine. The difference includes registration and all hosted-service startup work. Larger manifests, remote database latency and other providers require separate measurement.
