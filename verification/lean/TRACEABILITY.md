# DAG and durable execution evidence

The table uses [composition requirements](../../docs/specs/08-requirements-composition.md),
[durable progression](../../openspec/specs/durable-runtime/spec.md) and the
[write and replay contract](../../openspec/changes/verify-dag-execution-contract/specs/durable-persistence-and-outbox/spec.md).
The [integrated verification requirements](../../openspec/changes/verify-dag-execution-contract/specs/dag-execution-verification/spec.md)
define the history properties. Each theorem is in the Orca namespace. C# entries give file stem and method.
The test column identifies executable evidence for the associated production rule. It does not
assert that the test covers every hypothesis of the theorem.

| ID | Requirement | Guarantee and boundary | Lean theorem | Production | Test or comparison |
| --- | --- | --- | --- | --- | --- |
| G01 | Progression | Structural rows and acyclicity, fixed valid metadata | Dag.validate_iff | DagRunValidation.GraphNodes | Program.ProductionAccepts |
| G02 | CP-022 | Successful direct dependencies before mapping | Scheduler.select_iff | DurableDagMappingReader.Inspect | InMemoryProviderCertificationTests.DagScheduler_UsesOnlyDirectDetachedResultfulOutputs |
| G03 | CP-025 | Admit one node under the current capacity | Scheduler.authorize_respects_capacity | DurableDagAdmission.AdmitPreparedMappingAsync | DagRunCreationTests.Admission_RejectsCopiedReceiptAndRetainsTheOriginalAcrossOrdinalDeferral |
| G04 | CP-025 | Discard even a failed stale preparation | Scheduler.stale_preparation_rejected | DurableDagAdmission.AdmitPreparedMappingAsync | DagSchedulerTests.ShippedHost_DiscardsHigherReceiptWhenAChildJoinMakesLowerOrdinalReady |
| G05 | CP-023 | Duplicate child fact after the barrier | Join.duplicate_after_cancellation | DurableDagChildCoordinator.ValidateJoined | DagChildRecoveryTests.JoinRace.JoinRace_LostAckThenParentCancellation_ReplaysTheCommittedJoin |
| G06 | CP-026 | Changed authoritative output is rejected | Join.changed_output_rejected | DurableDagChildCoordinator.ValidateJoined | DagChildRecoveryTests.Reconciliation.Reconciliation_RejectsContradictoryJoinedOutput_ThenReplaysRestoredOperation |
| G07 | CP-027 | Replay agrees at each faithful checkpoint | Recovery.recover_eq_replay | DagRunStateReducer.Apply | SchedulerRecovery.Make |
| G08 | CP-028 | Cancellation removes pending and ready work | Recovery.cancellation_is_barrier | DurableDagRunCancellation.RequestRunCancellationAsync | InMemoryProviderCertificationTests.DagCancellationAndIntegrity_PreserveAdmissionsAndDeriveCancelledTerminal |
| G09 | Fresh | Historical duplicate remains readable, fresh gate rejects it | Cancellation.read_write_boundary | DagRunStoreRules.Append | InMemoryProviderCertificationTests.DagCancellation_RejectsFreshBarrierOutsideRunning |
| G10 | Fresh | Receipt replay uses the original version after ownership changes | Cancellation.receipt_precedence | DagRunStoreRules.Append | DagRunCertification.CancellationBarrierRejectsFreshWritesAsync |
| G11 | Fresh | Fresh gate excludes a duplicate barrier. Host test checks unchanged version | Cancellation.fresh_gate_iff | DurableDagRunCancellation.Observe | DagFacadeTests.FaultedRun_ThrowsFromWaitAndCancel_KeepsPreFaultStatus_ThenRecovers |
| G12 | Progression | A replaced ticket cannot authorize a later append | Fence.replaced_never_writes | DagRunStoreRules.MatchesLiveFence | FenceCases.Observe |
| G13 | Progression | One mutation per grant, possibly two records | Fence.committed_once | DagRunStoreRules.Append | FenceCases.Observe |
| G14 | CP-024 | Atomic terminal closure with successful nodes | Recovery.terminal_success_requires_all_succeeded | DagRunStateReducer.Apply | InMemoryProviderCertificationTests.DagLastNode_RequiresAtomicRunClosure |
| G15 | Admission | Actual admitted records respect ordinal, slot and dependency rules | Execution.history_admission_authorized | DurableDagAdmission.AdmitPreparedMappingAsync | DagSchedulerTests.ShippedHost_TwoReadyRootsWithOneSlotMapAndAdmitInAuthoredOrder |
| G16 | Outcomes | At most one join per ordinal across a history | Execution.child_join_commits_at_most_once | DurableDagChildCoordinator.ApplyChildTerminalAsync | DagChildRecoveryTests.JoinRace.JoinRace_ChangedTerminalOutputOnRedelivery_FaultsWithoutASecondJoin |
| G17 | Outcomes | A saved fact survives takeover and replay | Execution.history_preserves_saved_join | DurableDagChildCoordinator.ValidateJoined | DagChildRecoveryTests.JoinRace.JoinRace_LostAckThenParentCancellation_ReplaysTheCommittedJoin |
| G18 | Outcomes | Cancellation cannot resurrect work | Execution.cancellation_never_resurrects_work | DurableDagRunCancellation.RequestRunCancellationAsync | DagChildRecoveryTests.CancellationPump_MaterializesAnAuthorizedChildBeforeCancellingAndKeepsAdmissionUntilJoin |
| G19 | Outcomes | Model journal replay agrees at the current head | Execution.history_replay | DagRunStateReducer.Apply | SchedulerRecovery.Make |
| G20 | Outcomes | Faithful recovery creates no new work | Execution.recovery_is_read_only | DagRunStoreRules.ReadCheckpoint | SchedulerRecovery.Make |
| G21 | Outcomes | Success requires all nodes succeeded | Execution.successful_run_has_all_nodes_succeeded | DagRunStateReducer.Apply | DagChildRecoveryTests.ChildPump_RecoversDeterministicStartAndAtomicTerminalJoinWithoutDagOrDispatcher |
| G22 | Admission | A spent or superseded grant cannot write | Execution.spent_or_replaced_cannot_write | DagRunStoreRules.MatchesLiveFence | InMemoryProviderCertificationTests.DagFencedAppend_AtomicallyPersistsInputsAndAddressedNotices |
| G23 | Outcomes | Stream versions count records including terminal companions | Execution.version_coherence | DagRunStoreRules.Append | InMemoryProviderCertificationTests.DagLastNode_RequiresAtomicRunClosure |
| G24 | Fresh | Operation identity cannot be reused for another intent | Cancellation.changed_intent_conflicts | DagRunStoreRules.Append | DagRunCertification.CancellationBarrierRejectsFreshWritesAsync |
| G25 | Progression | Re-observing an issued lease cannot mint a fresh token | Fence.retry_preserves_grant | DagRunStoreRules.Acquire | FenceCases.Observe |
| G26 | Progression | An old request cannot represent a new grant in the integrated model | Execution.old_request_is_inadmissible | DagRunStoreRules.Acquire | FenceCases.Observe |
| G27 | Outcomes | Host commits have coherent stream coordinates including atomic closure | Execution.version_coherence | DagRunStoreRules.Append | HostTrace.Capture |
| G28 | Outcomes | A successful join remains readable after an abrupt database restart | Execution.history_preserves_saved_join | DagRunStoreRules.ReadCheckpoint | DagRunCertification.DatabaseCrash.DatabaseCrashRecoveryAsync |
| G29 | Fresh | A receipt returns the original version in the observed cancellation race | Cancellation.receipt_precedence | DagRunStoreRules.Append | DagRunCertification.Linearizability.ConcurrentCancellationLinearizesAsync |
| G30 | Checkpoint | Faithful checkpoint plus ordered tail equals full replay | Durable.checkpoint_recovery | DurableWorkflowAggregate.Rehydrate | LeanReplay.CompareAsync |
| G31 | Checkpoint | Equivalent journal cuts agree on version and phase | Durable.deterministic_replay | DurableAggregateLoader.LoadAsync | DurableRecovery.CompareLeanAsync |
| G32 | Checkpoint | An old writer loses after a nonempty commit | Durable.stale_after_commit | InMemoryWorkflowProvider.AppendAsync | LeanReplay.CompareAsync |
| G33 | Visit | The single retrying visit commits once on both terminal paths | Durable.committed_exactly_once | DurableWorkflowReplayApplier.Apply | DurableRecovery.CompareLeanAsync |
| G34 | Checkpoint | A terminal journal contains one closing fact | Durable.unique_terminal | DurableWorkflowReplayApplier.Apply | LeanReplay.CompareAsync |
| G35 | Visit | No logical visit occurs twice in the committed prefix | Multi.no_duplicate_visits | DurableWorkflowReplayApplier.Apply | Evidence.CheckAsync |
| G36 | Visit | A closed linear workflow has all visits in order | Multi.complete_in_order | DurableWorkflowAggregate.Rehydrate | Evidence.FinishAsync |
| G37 | Checkpoint | A delayed completion loses before the next admission | Multi.competing_writer_fenced | InMemoryWorkflowProvider.AppendAsync | Race.RunAsync |
| G38 | Checkpoint | PostgreSQL recovery resumes from the last committed prefix | Multi.restart_suffix | PostgreSqlWorkflowStore.AppendAsync | Database.RunAsync |
| G39 | Checkpoint | SQL Server recovery resumes from the last committed prefix | Multi.restart_suffix | SqlServerWorkflowStore.AppendAsync | Database.RunAsync |
| G40 | Governance | Matching shared bytes restore the logical payload | Storage.pack_roundtrip | PostgreSqlGovernancePayload.Decode | PostgreSqlResourceGovernanceCertificationTests.RepeatedBytesAreSharedWithoutChangingHistoryOrDependingOnHistoryForTheHead |
| G41 | Governance | Ordered reconstruction preserves the last logical record | Storage.latest_matches_replay | PostgreSqlResourceGovernanceStore.LoadLatestAsync | PostgreSqlResourceGovernanceCertificationTests.RepeatedBytesAreSharedWithoutChangingHistoryOrDependingOnHistoryForTheHead |
| G42 | Lease | On a stable snapshot each page matches scalar discovery | Pages.stable_page | LeaseCheckpointReader.ReadAsync | PageChecks.CompareAsync |
| G43 | Lease | Arbitrary page splits preserve candidate order and omit missing checkpoints | Pages.split_pages | LeaseCheckpointReader.ReadAsync | PageChecks.CompareAsync |
| G44 | Governance | Pool transfer conserves capacity | Lease.conserved | InMemoryResourcePoolStore.ConfirmAndReleaseAsync | Reconciliation.CompareAsync |
| G45 | Lease | A retained winner prevents a second release | Lease.no_second_release | InMemoryResourcePoolStore.ConfirmAndReleaseAsync | Reconciliation.CompareAsync |
| G46 | Lease | A quarantine closes only with the complete matching grant | Lease.quarantine_guard | DurableResourceLeaseRecovery.CanCloseQuarantinedLease | Reconciliation.CompareAsync |
| G47 | Publish | One applied input and one outbox record in every committed prefix | Delivery.no_orphan | PostgreSqlWorkflowStore.AppendAsync | Delivery.CheckAsync |
| G48 | Inbox | Same-batch recovery converges after either outcome | Delivery.retry_ambiguous | SqlServerWorkflowStore.AppendAsync | Delivery.RecoverAsync |
| G49 | Publish | A live lease excludes early takeover | Takeover.before_expiry | InMemoryWorkflowProvider.ClaimAsync | Takeover.RunAsync |
| G50 | Publish | Older attempts cannot settle a replacement claim | Takeover.all_old_attempts_fenced | InMemoryWorkflowProvider.MarkAsync | Takeover.RunAsync |
| G51 | Deadline | At the deadline a business return cannot claim timely success | Policy.strict_deadline | DurablePolicyWinnerSelector.ObserveException | PolicyChecks.CompareAsync |
| G52 | Deadline | Requested cancellation observed first prevents deadline retry | Policy.cancellation_wins | DurablePolicyWinnerSelector.OnTimer | Election.Explore |
| G53 | Publish | Visible delivery prefixes agree after stale writes and retries | Projection.same_trace | SqlServerWorkflowStore.AppendAsync | Differential.CompareAsync |
