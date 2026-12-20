# External workflow publication recovery

Tasks 1.3 and 3.3 implement DU-083 and the external publication portion of PR-081. The focused tests exercise AC-668.

## Host contract

Register the adapter as `OrcaCore.Durable.Hosting.IWorkflowEventDispatcher`. Implement the optional `IDestinationBoundWorkflowEventDispatcher` on that same adapter when the logical destination can be proved. Its `Destination` property identifies one immutable, case-sensitive sink. Choose a non-secret identifier that includes all routing choices affecting delivery. Replace the adapter and change the identifier when routing changes. Hosts representing the same logical sink must use the same identifier. If an adapter multiplexes destinations without a reliable binding, leave it unbound. Ordinary sends still work, and any dead letter from that publication permits resolution only.

`DurableEngineHostOptions.WorkflowEventFailureLimit` defaults to five. A nonpositive setting fails registration. The publication commit saves this limit, the destination, EventId, contract version, writer key and SHA-256 digest of the encoded outbound event. A later host cannot supply a missing historical proof or replace the limit. A successful redrive starts a fresh counter while retaining the original limit and attempt history.

Worker selection checks the writer and pinned destination. The pump decodes and verifies the committed event and resolves the writer before requesting send authority from the provider. The provider checks the exact claim, destination and current resend evidence and records possible entry before the adapter is called. A refusal causes no adapter call or failure charge. Reconciliation without delayed-send protection authorizes at most one new send entry. A lost acknowledgement after that entry requires fresh evidence.

## Reproduction

Run from the repository root with the .NET 10 SDK.

```powershell
dotnet test tests/OrcaCore.Hosting.Tests/OrcaCore.Hosting.Tests.csproj -c Release --filter 'FullyQualifiedName~ExternalPublicationRecoveryTests|FullyQualifiedName~WorkflowEventDispatcherTests|FullyQualifiedName~PublicSurfaceBoundaryTests|FullyQualifiedName~WorkflowCatalogReadinessTests|FullyQualifiedName~SampleHostSmokeTests'
```

Release verification with SDK 10.0.403 passed 35 of 35 cases. Three further runs of the nine recovery cases passed 27 of 27. The recovery cases use the InMemory provider, a controlled clock and replacement service providers sharing one store. The hosted path runs the real workflow-event background service. These checks establish host replacement and lease expiry in one process. Database restart qualification requires the corresponding provider suites.

| Case | Observed result |
| --- | --- |
| Manual then hosted delivery | Adapter-local cancellation released the claim. A thrown I/O error and a retryable result exhausted the original limit of two in three attempts despite the new host setting 99. Immediate retry during backoff was ineligible. |
| Delayed sender and lost acknowledgement | After lease expiry a second host reclaimed the publication. Unproven resend was denied. Missing or different mappings could not claim the authorized redrive. A compatible sender delivered the original identity and payload after producer completion. The late success could not settle the new generation. |
| Safety expiry or changed live mapping | Each blocked the call and opened a separate generation with zero charged failures and the original destination. |
| Cancelled batch during redrive | The same host reclaimed immediately. Two subsequent failures exhausted the original limit of two despite the replacement setting one. Five cumulative attempts included the cancelled one. |
| Reconciliation without delayed-send deduplication | The regression reproduced three calls before the one-use check. After the fix only the initial call and one authorized resend entered the adapter. Another attempt opened `resend-not-safe`. |
| Missing destination at publication | The original send ran but operator resend returned `Ineligible`. |
