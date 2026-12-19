# Integration coverage by issue

The [combined recheck](restored-tests.md) supersedes the counts here. All 141 integration cases passed, including 126 cases covering 55 numbered issues. The [issue inventory](issue-checks.json) includes closed reports and separate invoice trials. The table below preserves the earlier run.

All 138 cases passed on product source `ce21afe6`. 125 cases carry one of the 54 issue numbers between 80 and 135. The other 13 cases exercise the surrounding public surface. Numbers 121 and 131 are pull requests. The counts include theory rows once per input. They exclude repeat runs. Passing a regression does not attribute its original cause to workflow ownership.

These methods are in [the integration suite](../../../../tests/OrcaCore.Integration.Tests). See the [implementation record](implementation-evidence.md) for the baseline, changed schedules and limits.

| Report | Passing cases | Test methods |
|---|---:|---|
| [#80](https://github.com/dekrevedko/Workflow-orca/issues/80) | 2 | `PaymentDeliveryTests.Issue80_PaymentSurvivesImmediateAndQueuedGrant` × 2 |
| [#81](https://github.com/dekrevedko/Workflow-orca/issues/81) | 1 | `PaymentDeliveryTests.Issue81_PaymentSurvivesAcknowledgementAndRestart` |
| [#82](https://github.com/dekrevedko/Workflow-orca/issues/82) | 6 | `DefinitionContractTests.Issue82_DurableRegistryRejectsRoleSwapAndPreservesOriginalBinding` × 2, `DefinitionContractTests.Issue82_EphemeralRegistryRejectsRoleSwapAndPreservesOriginalBinding` × 2, `DefinitionContractTests.Issue82_StagedCatalogRejectsConflictingStateRolesBeforeDeduplication` × 2 |
| [#83](https://github.com/dekrevedko/Workflow-orca/issues/83) | 4 | `ItemPublicationTests.Issue83_DispatchesTypedReceiptDefinedOnlyInsideItem` × 3, `ItemPublicationTests.Issue83_UnsupportedItemPayloadReportsItsNestedLocation` |
| [#84](https://github.com/dekrevedko/Workflow-orca/issues/84) | 2 | `WaitOwnershipTests.Issue84_ConcurrentInvoicesHaveOnePayee`, `WaitOwnershipTests.Issue84_ConcurrentInvoicesHaveOnePayeeAfterRestart` |
| [#85](https://github.com/dekrevedko/Workflow-orca/issues/85) | 2 | `WaitOwnershipTests.Issue85_RejectedInvoiceCannotSubscribeAfterOwnerCompletes`, `WaitOwnershipTests.Issue85_RejectedInvoiceRemainsFailedAfterRestart` |
| [#86](https://github.com/dekrevedko/Workflow-orca/issues/86) | 1 | `PostgreSqlOwnershipTests.Issue86_LongIdentifiersRemainDistinctThroughRecoveryAndReplay` |
| [#87](https://github.com/dekrevedko/Workflow-orca/issues/87) | 1 | `PostgreSqlOwnershipTests.Issue87_FreshAndWarmWorkersConvergeOnOneJournal` |
| [#88](https://github.com/dekrevedko/Workflow-orca/issues/88) | 1 | `DurableDispatchTests.Issue88_ReplayDuringBusinessStepRecoversSameOwner` |
| [#89](https://github.com/dekrevedko/Workflow-orca/issues/89) | 1 | `PostgreSqlOwnershipTests.Issue89_LosingEnvelopeKeepsEventConflictAcrossReplay` |
| [#90](https://github.com/dekrevedko/Workflow-orca/issues/90) | 4 | `ActivitySessionRecoveryTests.Issue90_IdleProviderSessionLossAllowsSameKeyRecoveryForAnUnrelatedStart`, `RemoteCancellationTests.Issue90_LiveOwnerRollsBackBeforeCancellationFinalizes` × 2, `RemoteCancellationTests.Issue90_LostDatabaseSessionDoesNotBlockReplacementFinalization` |
| [#91](https://github.com/dekrevedko/Workflow-orca/issues/91) | 2 | `FailureBoundaryTests.Issue91_ColdTerminalReadRetainsExactOrderedCauses` × 2 |
| [#92](https://github.com/dekrevedko/Workflow-orca/issues/92) | 3 | `FailureBoundaryTests.Issue92_OrderedMergeClassifiesBusinessAndUnexpectedFailures` × 3 |
| [#93](https://github.com/dekrevedko/Workflow-orca/issues/93) | 1 | `DurableDispatchTests.Issue93_BlockedItemOutlivesContinuationBackoffWithoutPoison` |
| [#94](https://github.com/dekrevedko/Workflow-orca/issues/94) | 1 | `DeadlineDispatchTests.Issue94_WorkflowDeadlineCancelsActiveBody` |
| [#95](https://github.com/dekrevedko/Workflow-orca/issues/95) | 1 | `FailureBoundaryTests.Issue95_ApplicationCancellationConsumesOneRetry` |
| [#96](https://github.com/dekrevedko/Workflow-orca/issues/96) | 1 | `DurableDispatchTests.Issue96_FixedDelayEndsBeforeRetryAttemptStarts` |
| [#97](https://github.com/dekrevedko/Workflow-orca/issues/97) | 1 | `DurableDispatchTests.Issue97_SynchronousPrefixDoesNotHoldLogicalTimeout` |
| [#98](https://github.com/dekrevedko/Workflow-orca/issues/98) | 1 | `DeadlineDispatchTests.Issue98_LastLeasedTimeoutFencesLateBodyAndRetainsCapacity` |
| [#99](https://github.com/dekrevedko/Workflow-orca/issues/99) | 1 | `DurableDispatchTests.Issue99_BlockedStartDoesNotBlockUnrelatedStartOrCompletedReplay` |
| [#100](https://github.com/dekrevedko/Workflow-orca/issues/100) | 1 | `DurableDispatchTests.Issue100_OneThrottleSlotCannotChangeTimeoutToWaiting` |
| [#101](https://github.com/dekrevedko/Workflow-orca/issues/101) | 1 | `GenerationBoundaryTests.Issue101_ReplacementHostExpiresIdleSecondPageWithoutFurtherInput` |
| [#102](https://github.com/dekrevedko/Workflow-orca/issues/102) | 2 | `GenerationBoundaryTests.Issue102_RootConsumesApprovalOnRollover` × 2 |
| [#103](https://github.com/dekrevedko/Workflow-orca/issues/103) | 1 | `DurableDispatchTests.Issue103_SlowHealthyStepDoesNotReenterOrRecordPumpFailures` |
| [#104](https://github.com/dekrevedko/Workflow-orca/issues/104) | 1 | `ColdRecoveryTests.Issue104_OldWorkerLeavesNewVersionRunnableForOwner` |
| [#105](https://github.com/dekrevedko/Workflow-orca/issues/105) | 1 | `LeaseCancellationTests.Issue105_CancelWaitOnlyLeaseReleasesCapacityToNextInvoice` |
| [#106](https://github.com/dekrevedko/Workflow-orca/issues/106) | 2 | `StructuralFailureTests.Issue106_MissingDynamicPoolFailsOnlyRequestingItem`, `StructuralFailureTests.Issue106_RootRejectionKeepsTypedDetailsAndSettlesTheKey` |
| [#107](https://github.com/dekrevedko/Workflow-orca/issues/107) | 1 | `ColdRecoveryTests.Issue107_HistoricalParkDiagnosticStaysOnOperationalProjection` |
| [#108](https://github.com/dekrevedko/Workflow-orca/issues/108) | 1 | `ColdRecoveryTests.Issue108_ExpiredWaitKeepsItsOriginalLocationAcrossReplacement` |
| [#109](https://github.com/dekrevedko/Workflow-orca/issues/109) | 7 | `StructuralFailureTests.Issue109_DurableStructuralFailureCommitsAtItsInstruction` × 6, `StructuralFailureTests.Issue109_ThrowingReturnFailsOnlyRequestingItem` |
| [#110](https://github.com/dekrevedko/Workflow-orca/issues/110) | 6 | `StructuralFailureTests.Issue110_EphemeralSelectorFailureSettlesAcrossSuspension` × 6 |
| [#111](https://github.com/dekrevedko/Workflow-orca/issues/111) | 3 | `FailureBoundaryTests.Issue111_DiagnosticTextCannotBreakTerminalPersistence` × 3 |
| [#112](https://github.com/dekrevedko/Workflow-orca/issues/112) | 2 | `DeadlineDispatchTests.Issue112_LongTimersCanBeArmedAndShortWorkCompletes` × 2 |
| [#113](https://github.com/dekrevedko/Workflow-orca/issues/113) | 1 | `BatchDrainTests.Issue113_InterruptedNotificationBatchIsImmediatelyClaimable` |
| [#114](https://github.com/dekrevedko/Workflow-orca/issues/114) | 18 | `FieldContractTests.Issue114_InboundPayloadCannotCollapseBeforeEventIdentityCheck`, `FieldContractTests.Issue114_IncludedFieldSurvivesAndDistinguishesStartFacts`, `FieldContractTests.Issue114_RejectsUnencodedMembersBeforeOwnership` × 7, `NestedFieldContractTests.Issue114_AliasPreservesTwoIndependentFields`, `NestedFieldContractTests.Issue114_AnAliasDoesNotBypassTheBaseContract`, `NestedFieldContractTests.Issue114_HiddenIncludedFieldsNeedDistinctWireNames`, `NestedFieldContractTests.Issue114_IgnoredOverrideDoesNotReviveItsBaseMember`, `NestedFieldContractTests.Issue114_InheritedIncludedFieldPreservesStartIdentity`, `NestedFieldContractTests.Issue114_NewPropertyIsNotAnOverride`, `NestedFieldContractTests.Issue114_PrivateBaseFieldCannotCollapseEventIdentity`, `NestedFieldContractTests.Issue114_RejectOmittedNestedFieldsFromPrivateBaseMembers` × 2 |
| [#115](https://github.com/dekrevedko/Workflow-orca/issues/115) | 1 | `BatchDrainTests.Issue115_InterruptedRenewalBatchIsImmediatelyClaimable` |
| [#116](https://github.com/dekrevedko/Workflow-orca/issues/116) | 1 | `BatchDrainTests.Issue116_InterruptedImportsReleaseUnenteredGroups` |
| [#117](https://github.com/dekrevedko/Workflow-orca/issues/117) | 1 | `DurableDispatchTests.Issue117_RecoveredSiblingsEachEnterOnFirstAttempt` |
| [#118](https://github.com/dekrevedko/Workflow-orca/issues/118) | 4 | `DeadlineDispatchTests.Issue118_CompleteWithinCoversActiveSteps` × 4 |
| [#119](https://github.com/dekrevedko/Workflow-orca/issues/119) | 1 | `DeadlineDispatchTests.Issue119_SlowTimerCannotBlockAnotherInstancesWakeup` |
| [#120](https://github.com/dekrevedko/Workflow-orca/issues/120) | 2 | `WaitOwnershipTests.Issue120_BoundFanoutCopiesSurviveLaterExclusiveWait`, `WaitOwnershipTests.Issue120_PostgreSqlFanoutDoesNotCompeteWithNewSubscriber` |
| [#122](https://github.com/dekrevedko/Workflow-orca/issues/122) | 1 | `PumpFaultIsolationTests.Issue122_OnlyTheFailedTimerNeedsAnotherClaim` |
| [#123](https://github.com/dekrevedko/Workflow-orca/issues/123) | 1 | `PumpFaultIsolationTests.Issue123_FailedContinuationMarkDoesNotCancelOrSkipOtherCharges` |
| [#124](https://github.com/dekrevedko/Workflow-orca/issues/124) | 2 | `DefinitionOwnershipTests.Issue124_ConflictingCatalogCannotPoisonAnotherWorkersContinuationOrBindAPartialBatch`, `DefinitionOwnershipTests.Issue124_SimultaneousRegistrationsOnEmptyStoreElectOneStructure` |
| [#125](https://github.com/dekrevedko/Workflow-orca/issues/125) | 11 | `RuntimeSignalTests.Issue125_EphemeralReportsLogicalOutcomesAndAttemptSpans` × 9, `RuntimeSignalTests.Issue125_InMemoryCountsOnlyDuplicateAdmissions`, `RuntimeSignalTests.Issue125_PostgreSqlCountsOnlyDuplicateAdmissions` |
| [#126](https://github.com/dekrevedko/Workflow-orca/issues/126) | 2 | `HostedPolicyTests.Issue126_EightInstancesCanAdvanceInOnePumpDespiteSmallerPerInstanceLimit`, `HostedPolicyTests.Issue126_RegisteredWorkersUseFixedClaimAndRecoveryPolicy` |
| [#127](https://github.com/dekrevedko/Workflow-orca/issues/127) | 1 | `LeaseFailureBoundaryTests.Issue127_ReviewOnOnePoolUpdatesBothDiagnosticViewsWithoutReclaimingEitherTicket` |
| [#128](https://github.com/dekrevedko/Workflow-orca/issues/128) | 2 | `LeaseFailureBoundaryTests.Issue128_ReplacementFinishesReleasedFailureWithoutReenteringStep`, `LeaseFailureBoundaryTests.Issue128_TerminalFailureWaitsForExactPairRelease` |
| [#129](https://github.com/dekrevedko/Workflow-orca/issues/129) | 1 | `SnapshotConsistencyTests.Issue129_SnapshotAcrossPaymentMatchPreservesTheEntireWaitOrObservesRunning` |
| [#130](https://github.com/dekrevedko/Workflow-orca/issues/130) | 1 | `DeadlockRecoveryTests.Issue130_DeadlockVictimAndCommittedRetryAreDistinctObservations` |
| [#132](https://github.com/dekrevedko/Workflow-orca/issues/132) | 4 | `EphemeralAttemptBoundaryTests.Issue132_ClockCorrectionCannotStrandTheOnlyTimer` × 4 |
| [#133](https://github.com/dekrevedko/Workflow-orca/issues/133) | 1 | `LeaseCancellationTests.Issue133_DeadlineCannotPublishUntilTheEntireQueuedDemandIsCancelled` |
| [#134](https://github.com/dekrevedko/Workflow-orca/issues/134) | 1 | `EphemeralAttemptBoundaryTests.Issue134_TimeoutPublishesWhileSynchronousTransactionOwnsCapacity` |
| [#135](https://github.com/dekrevedko/Workflow-orca/issues/135) | 2 | `EphemeralAttemptBoundaryTests.Issue135_ConfiguredRetryAlsoCoversInitialDispatch`, `EphemeralAttemptBoundaryTests.Issue135_IndependentQueryCancellationRetriesAfterRollback` |
