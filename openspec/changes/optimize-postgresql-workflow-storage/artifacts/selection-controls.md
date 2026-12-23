# PostgreSQL selection controls

These checks exercise the [stock claim transaction](../../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.cs#L1322) and its [complete selector](../../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.ContinuationClaims.cs). They establish the behavior a candidate has to match. Read-only plans cannot demonstrate safe lease publication.

| Schedule | Observation and scope |
|---|---|
| [Concurrent grouped, direct and mixed claims](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlStorageReservationTests.cs#L175) | A database barrier holds a grouped grant. Two selectors that can take continuations wait while the status lane progresses. After release both observe the new lease and leave the untagged sibling pending. The mixed worker also rejects swapped targets and requires stream proof. |
| [A locked before B, then C](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlWorkerSelectionTests.cs#L36) | With two slots and a two- or three-row cap, C takes a slot even when B alone could fill the page. After unlock both A rows remain available on their first attempt. Further cases exercise delayed, foreign and unsupported work and activation repair. |
| [Grouped and ordinary workers](../../../../tests/OrcaCore.ProviderCertification/GroupedContinuationCertification.cs) | Two roots race. Verify singleton legacy heads, ordering across rounds, a released sibling excluded by a live claim, exact expiry, new attempt numbers and rejection of stale release, poison and completion. Expiry uses controlled provider time. |
| [Direct recovery](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlContinuationClaimTests.cs) and [timers](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlTimerSchedulerCertificationTests.cs) | Check progress on other streams and lanes, redelivery after expiry, replacement fencing and failed renewal across stores. |
| [Cancelled reader](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlClaimCancellationTests.cs) | Observe the actual advisory wait, cancel and dispose before opening the gate. A fresh root polls without a signal, receives both rows on attempt one and settles them. A separate session verifies persisted terminal states. This exercises cancellation before grant. |
| [DAG discovery](../../../../tests/OrcaCore.ProviderCertification/DagDiscoveryCacheCertification.cs) | A remote join advances history after a cached empty result. Controlled discovery recovers the ready node despite the lost wake, with and without scheduler restart. |
| [Hosted shutdown](../../../../tests/OrcaCore.ProviderCertification/ContinuationRefillTests.cs#L116) | InMemory with a controlled clock covers a late claim return, a stale release after successor reclaim, no step entry and no further claim. This complements database cancellation. It does not simulate every PostgreSQL host termination point. |
| [Redrive generation](../../../../tests/OrcaCore.ProviderCertification/DeadLetterCertification.cs#L162) | Competing redrive calls produce one outcome. A failure tied to the previous delivery generation cannot poison its replacement. Delivery generation and continuation attempt are separate checks. |

## Debug reproduction

At the phase 4 review after 106e2554, the first filter passed 33/33. The repeat after making the advisory poll clock explicit passed 5/5 including four dead-letter tests and the repeated cancellation test. The hosted controls passed 6/6. No skips. These schedules bound the tested interleavings and give no throughput or deployment guarantee.

~~~powershell
$pg = 'tests/OrcaCore.Providers.PostgreSql.Tests'
dotnet test $pg -c Debug --filter 'FullyQualifiedName~PostgreSqlClaimCancellationTests|FullyQualifiedName~PostgreSqlWorkerSelectionTests|FullyQualifiedName~PostgreSqlStorageReservationTests|FullyQualifiedName~PostgreSqlContinuationClaimTests|FullyQualifiedName~PostgreSqlTimerSchedulerCertificationTests|FullyQualifiedName~DagScheduler_CachedNoReadyRunRecoversRemoteJoinAfterLostWake'
dotnet test $pg -c Debug --filter 'FullyQualifiedName~PostgreSqlClaimCancellationTests|FullyQualifiedName~PostgreSqlDeadLetterTests'
dotnet test tests/OrcaCore.ProviderCertification -c Debug --filter 'FullyQualifiedName~ContinuationRefillTests'
~~~
