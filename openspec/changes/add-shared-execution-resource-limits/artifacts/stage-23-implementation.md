# Stage 2.3 implementation checkpoint

[PR #143](https://github.com/dekrevedko/Workflow-orca/pull/143) is integrated at `ba642b4c`. The [independently reviewed contract](stage-23-contract.md) and [synchronization record](stage-23-openspec-provenance-2026-12-23.md) precede this implementation. The independent public API review accepted 151 additions and zero removals across OrcaCore, Durable.Hosting and Engine.Ephemeral. The [API amendment](../../../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/execution-resource-api-amendments.json) preserves the prior baseline.

## One shared budget

```csharp
var ordersDb = ExecutionResourceName.Create("orders-db");
var resources = ExecutionResourceCatalog.Create(b =>
    b.For(ordersDb).OnThisHost().MaxConcurrent(4).ForClass("slow").MaxConcurrent(2));
```

Assign `resources` to `EphemeralEngineHostOptions.ExecutionResources`. Use `.Then<SaveOrder>().UsingResource(ordersDb)` for a particular occurrence. Put `[UsesResource("orders-db", "slow")]` on the exact `SaveInvoice` class for a default. At most two slow invoices can run within the four shared slots. Matching declarations consume one slot. Conflicting declarations fail during authoring. Split long calculations and notifications from the named database step because admission covers the whole physical attempt.

Insert `.MaxStarts(10, TimeSpan.FromMinutes(1))` after `.MaxConcurrent(4)` for ten starts across the host in a rolling minute. Choose `.MaxStartsPerLane(10, TimeSpan.FromMinutes(1))` instead for up to forty starts on four logical lanes. Lanes do not identify actual pooled connections. Retries need a new admission. An uncooperative timed-out step keeps its slot until physical return. Restarting the host resets its local limits.

## Evidence and boundaries

- The Release solution built without warnings. Core passed 458 tests, Ephemeral 754, Durable 424, Hosting 212 and Infrastructure 330. Hosting skipped 64 explicit cases. Fourteen infrastructure checks also passed against a fresh package feed. Strict OpenSpec validation passed all 65 items.
- Both #77 controls passed separately from ordinary admission. Unproven rollback held both protected tickets until verified stop, and verified-stop recovery drained all four posting waves.
- `ExecutionResourceTests` covers fingerprint normalization, unsafe combinations, immutable configuration, registration failures, oldest eligible selection, rolling windows, provisional charges, cancellation and policy faults. `HostGovernanceExecutionTests` shares capacity across step types. `RetryCapacityTests` checks physical ownership. `DurableWorkflowCatalogTests` checks dynamic rejection and all-or-nothing startup.
- A fresh packaged Windows x64 Native AOT consumer checked trimmed attribute resolution, fingerprint equivalence and missing-resource rejection. This targeted probe gives no wider platform qualification.
- A packaged Ephemeral smoke run submitted 10,000 unique starts, every third one an invoice. The first bodies waited for submission to finish, then each yielded once. All 10,000 outputs matched their inputs, with 10,000 physical entries, a peak of four, a slow peak of two and zero remaining active. Synthetic bodies exercised queueing and release. The [provider measurement protocol](stage-23-contract.md#measurement-contract) still requires real writes.
- Independent source re-review cleared the fixes for expired custom decisions, cancelled branch waiters and internal Durable registration. A deferred request can lose its original position on provisional expiry. Sustained changes can repeatedly invalidate an advanced policy snapshot. Prove bounded progress under churn and preserve age before closing fairness qualification.
- Durable ordinary admission, including local limits on a Durable host, rejects configuration or registration before installation. Activation requires worker matching, atomic dispatch authorization and recoverable parking. Protected execution keeps its separate verified-stop contract. No schema or provider protocol changes are part of this checkpoint.
- At Stage 2.3 the first three criteria had scoped test coverage. After integration the [acceptance map](stage-23-contract.md#acceptance-map-for-synchronization) uses AC-701 through AC-706. AC-704 has provider tests and AC-705 and AC-706 still have outstanding acceptance obligations. Complete [sections 4–7](../tasks.md) before claiming provider, sample or release qualification. Managed integration and predictive scheduling remain separate proposals.
