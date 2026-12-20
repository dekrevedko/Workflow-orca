# Worker activation and handoff evidence

## Scope

Debug testing used .NET SDK 10.0.403 with the project test runners and no skipped cases in the listed runs.

| Test assembly | Selection | Passed |
| --- | --- | ---: |
| OrcaCore.Engine.Durable.Tests | All engine tests including three pre-checkpoint deadline cases | 386 |
| OrcaCore.Engine.Ephemeral.Tests | All engine tests | 725 |
| OrcaCore.Hosting.Tests | DagChildRecoveryTests methods starting with ChildPump_, CancellationPump_, MissingInstalledDefinition_ and FailedJoin_ | 10 |
| OrcaCore.Integration.Tests | CurrentSurface issues #104, #105 and #108 with PostgreSQL 17 | 3 |

These are focused development runs. The engine tests use in-process stores and independently constructed runtimes. The deployment check in [pending-start-baseline.md](pending-start-baseline.md) exercises an actual process change against PostgreSQL for a pending start. The dynamic reader cases below use cold registries within a single process. The pre-checkpoint crash cases reproduce the persisted state left by a dead worker by abandoning its grant. They do not measure OS termination or recovery latency.

## Activation and delivery controls

* **2.1** Ephemeral rechecks running state, reader readiness and the selected wait under owner serialization. ConcurrentDuplicateAndConflict_AreClassifiedBeforeTheSuccessorCanConsumeThem queues both duplicate and conflicting receipts behind an active continuation. Only a new receipt can advance the successor. The suite also exercises TypedDynamicWait_IsRegisteredAndResumedThroughItsDescriptor, Completed_RejectsStartsAndTypedIngressBeforeInvokingPayloadCode and StopFencesAnUnacceptedInvocationBeforeItsPhysicalReturn.
* **3.1** Issue104_V1CannotPoisonOrClaimAcceptedV2Start covers inline acceptance, duplicate ingress and four background polls with a one-failure threshold. Both the catalog and low-level variants retain the original pending intent and zero handoff failures. A fresh v2 runtime materializes one start and one match. The PostgreSQL #104 test also exercises replacement of a worker with a pending continuation.
* **3.2** ByteOnlyHandoff_PreservesTheOriginalDynamicReaderAcrossWorkerReplacement transfers bytes through a callback using a renamed DTO with the same schema. Eight ordinary claim rounds and eight direct drives with the wrong nominal reader leave one match, no consumption, no failed attempt and no park. An exact reader consumes once. A separate branch elects the original deadline on the incompatible worker and preserves duplicate classification.
* **3.3** BusySibling_DoesNotExhaustInboxFailureBudget holds a physical sibling while a peer polls eight times with a two-failure limit. No handoff retry or poison is recorded. Release permits one match. ForeignInboxPolls_DeferToBoundPartitionOrCallbackWithoutChargingAttempts covers repeated foreign-partition polls, preservation of the owner epoch and delivery by the original partition or a callback-only reader. InboxPump_IsolatesRecordsAndRevisitsFailuresWithoutDrainingNewAcceptance covers genuinely thrown and returned provider errors.
* **3.5** ControlOnlyDiscovery_RecoversDeadOwnerAndElectsDeadlineBeforeCancellation loses the owner after registering remote cancellation but before committing its fact. A worker with no definitions discovers the obligation and commits one terminal outcome, with timeout winning at expiry. V1OnlyWorker_ExpiresCrashedV2InitWithoutCheckpointOrTimer round-trips the deadline on the start event, checks the authority wake before and at expiry, and verifies timeout with only v1 installed. The cases include a clean release and deadlines on either side of grant expiry. ControlOnlyCancellation_RequiresExactWaitOnlyLeaseEvidence releases a verified wait-only lease. Missing or mismatched proof and protected steps on either side of the wait leave the lease quarantined. DAG tests retain deterministic child start, cancellation, atomic join, parent wake, missing-definition retry and corrupt-output controls.
