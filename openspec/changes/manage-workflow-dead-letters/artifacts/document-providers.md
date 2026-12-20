# InMemory and SQL Server recovery qualification

The process-local store changes its ledger, delivery and instance under its existing gate. SQL Server stores these records inside the workflow document. A command first discovers the original target, then locks that instance before the workflow document, checks the incarnation and samples provider time after loading. The receipt, audit entry, updated delivery and recoverable wake commit together. External claims that can retire unsafe redrives save the full document even when they return no dispatchable rows. The narrower outbox update is reserved for lanes that cannot open episodes.

## Focused verification

Use the .NET 10 SDK, Release configuration and separate artifact roots for concurrent runs. SQL Server cases used the Testcontainers SQL Server 2022 image. Run from the repository root.

```powershell
dotnet test tests/OrcaCore.ProviderCertification -c Release --filter "FullyQualifiedName~DeadLetter"
dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Release --filter "FullyQualifiedName~SqlServerDeadLetterTests|FullyQualifiedName~SqlServerInitializationFaultTests|FullyQualifiedName~AcceptedInboxEnvelope_CanTransition"
dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Release --filter "FullyQualifiedName~SqlServerWorkerSelectionTests|FullyQualifiedName~SqlServerTypedSubscriptionTests"
```

- InMemory passed all three focused tests. These cover sibling isolation, authorized repair, duplicate receipts, wait replacement, uncertain publication and purge versus redrive.
- SQL Server passed the recovery and initialization tests, plus the regression keeping a consumed delivery applied. Tests open independent service providers against the same schema. A native update trigger forces transaction failure before poison and resolution commit. Each rollback preserves the entire document byte for byte. A fresh provider recovers the original result. The test checks persisted audit outcomes including denied reads and replay.
- The worker-selection and subscription regression run passed all seven cases alongside three recovery tests. An earlier large fanout run hit the transaction budget. Writing the recovery member before large histories allowed the rerun to pass without extending the budget.
- Both native initialization schedules were checked with the updated migration digest and catalog pins through `validate_initialization_output`. Removing the recovery constraint while leaving the journal intact prevents cold initialization. The startup test is separate from the two pinned initialization schedules.
- An early broader run used a superseded test expecting already-consumed deliveries to become poisoned. The updated focused test passed. These counts describe the named runs only.

## Limits

SQL Server remains an experimental shared-document provider. This checks transaction behavior on fresh schemas and rejection of incompatible startup state. It does not qualify a schema upgrade, a production throughput target, or a live broker. The gate and SQL document retain receipts, episodes and audit history across delivery cleanup. Storage grows with that retained history. InMemory retains the records only for the lifetime of the provider. The provider fixtures use synthetic identities and transport evidence. Production authorization and evidence verification remain responsibilities of the operator host.
