# SQL Server selection and record controls

The [selector](../../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowRecords.Selection.cs) uses an all-member witness and retains missing activation owners independently of the page. The [claim transaction](../../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStore.cs#L191) defers one repair when work was returned. It samples time again after loading authority. Keep all three checks even if discovery gets faster.

| Control | Required observation |
|---|---|
| [DirectReadsPreserveOrdinalWhileWorkersRotateReleasedRows](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerSelectionControlTests.cs) | A mixed selector with status rows and reverse ID order takes the oldest ordinal twice across releases. The ordinary worker instead takes the earlier worker turn, then settles the original row at attempt three. |
| [NonemptyPagesStillRepairEarlierMissingActivation](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerSelectionControlTests.cs) | The oldest wake lacks a binding but has a committed start. Three later streams supply ready work. The first successful poll schedules repair and the second returns that older wake without requiring any empty poll. |
| [ClockRollbackRevalidatesLeaseOutsideTheLoadedPage](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerSelectionControlTests.cs) | Acquire the first row normally. Isolate the SQL page and final state-engine check in a rollback-only transaction. The page contains only its sibling. Supply an eligible target and move the final clock from discovery after expiry to one millisecond before expiry. The sibling stays blocked until the boundary. This isolates the membership witness and does not simulate a physical clock change or publish a second lease. |
| [Worker selection](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerWorkerSelectionTests.cs) and [shared grouping certification](../../../../tests/OrcaCore.ProviderCertification/GroupedContinuationCertification.cs) | Existing cases cover incompatible and delayed work, missing proof, untagged singleton service, locked heads and siblings, skipped authorities, worker bounds, extras, partial release, live exclusion, overflow rollback, stale attempts and an empty read followed by late work. |
| [Timer replacement](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerTimerSchedulerCertificationTests.cs) and [group recovery](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerGroupedRecoveryTests.cs) | Keep the independent timer controls and killed-claimant schedules. A read-only benchmark does not exercise either. |
| [StartRecords_RoundTripExactlyAndMalformedBatchRollsBack](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerRecordTransportTests.cs) | Compare the text parameter and [gzip transport](binary.patch) on the start columns of the migrated table. Check exact keys differing by a trailing space, UTF-16 byte count, combining characters, supplementary characters, digest, nulls, long JSON, two affected rows and typed payload equality. Malformed JSON must produce SQL error 13609. Roll back the earlier writes and verify zero rows from another session. |
| [OutboxSelectionCoordinates_RequireExactNativePayloadEvenForLongLanes](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerSchemaTests.cs) | Reject inconsistent metadata, including differences after 4,000 characters. The isolated transport control leaves the ordinary writer's row count, stale revision and integrity checks in place. It does not qualify arbitrary compressed stream damage, every record family or a deployment. |

## Reproduction

The final Debug run passed 5/5 in 5 seconds with no skips. The initial run passed 4/4 before adding the direct ordering control. An earlier build error came from accessing an internal property. The test now creates the tagged item through the shared provider fixture.

~~~powershell
dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Debug --filter 'FullyQualifiedName~SqlServerSelectionControlTests|FullyQualifiedName~SqlServerRecordTransportTests'
~~~
