# Protected work in Durable workflows

Use a durable resource lease when the capacity consumed by an external action matters after the process that started it exits. The workflow owner controls admission and publication. Only the integration knows whether an external action actually stopped. The Ephemeral engine keeps its existing process-local behavior.

## Choose the evidence policy before rollout

| Work | Evidence to configure | Result at exit |
| --- | --- | --- |
| Synchronous step that completes all its work before returning | Default engine policy | A successful return resolves that invocation. An earlier uncertain attempt still matters. |
| Failed attempt that rejected or rolled back every effect | A trusted reader that can prove rejection or complete rollback | A verified clean attempt can retry on another compatible worker and release automatically. |
| Submission whose job outlives the call | A trusted reader with a terminal validator after the wait | A matched report wakes the workflow. The validator must prove termination of the exact accepted job. |
| Lost acknowledgement, timeout or unrelated send that might have escaped rollback | Retain the original lease | The engine preserves uncertainty across successful retries. Exiting the scope detaches the whole group in quarantine. |

An exception, workflow status, idempotent receipt or elapsed deadline alone cannot certify rollback. For a payment that also sends email, a rolled-back payment transaction cannot prove the email was never sent.

### Register a trusted reader

The following host fragment uses the application step type and a reader supplied by the integration. See the [working PostgreSQL reader](../../tests/OrcaCore.Integration.Tests/ProtectedEvidenceStore.cs) and the [accepted job and validator example](../../tests/OrcaCore.ProviderCertification/ProtectedEffectEvidenceTests.cs).

~~~csharp
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Hosting.ResourceLeases;

static void RegisterPostingPolicy<TStep>(
    IServiceCollection services,
    ProtectedEffectIssuer issuer,
    IProtectedEffectReader? reader)
{
    services.AddSingleton(new ProtectedEffectPolicy(typeof(TStep), issuer));
    if (reader is not null)
        services.AddSingleton<IProtectedEffectReader>(reader);
}
~~~

Register the same policy before installing the catalog on every participating host. The issuer identifies the integration, protocol version and immutable policy digest. Supplying an exact step path also requires its definition ID and version. Use a new definition version for a different policy. A host without the matching reader defers new business work. A host with the matching plan can still finish an existing close.

The integration records the opaque `ProtectedEffectQuery.CurrentCorrelation` while it owns the call. Continue to use `context.Execution.OperationId` for business idempotency. Every physical invocation gets a fresh correlation, including when a worker repeats the same logical operation. Keep the authoritative record durable and independently verifiable. The reader must authenticate it, check its scope, and return a stable evidence ID and reference. Return no evidence if the conclusion is uncertain. Reads are bounded to two seconds and must have no side effects. Protect reader registration and access to the source as privileged operations.

For an external lifetime, supply the validator type as `TerminalValidator` on the policy. Put the validator immediately after the dynamic wait or after the intervening structural wait within the same lease. The reader identifies the accepted incarnation and binds terminal evidence to the original submission. Reusing a prior receipt for a different verdict or dispatch leaves the work unresolved.

## Understand a blocked workflow

The engine records a private decision before an ordinary close. Governance releases the exact original tickets and records its receipt. A subsequent workflow commit publishes the outcome. A crash at either boundary can be recovered without replaying the original business step. An elected root failure remains the winner if a deadline arrives during close. A local branch failure leaves the workflow deadline eligible.

An item awaiting a close retains its own slot. Other runnable items can finish. Both joins await all their outcomes. A committed quarantine permits the workflow to continue, including a merge, while blocking dependent acquisition and rollover. Completion can therefore coexist with reserved capacity. A newly promoted waiter may already own released capacity.

1. Inspect outstanding tokens through the trusted `IDurableResourceLeaseDiagnostics` host service and compare the complete ticket group. Check pool reservations, queue depth and review state. A point lookup retries up to three times if another branch commits during the read. A missing result alone cannot prove that capacity is free.
2. For repair history, register `IProtectedSettlementAuthorization` using the authenticated operator session. Resolve `IProtectedSettlementDiagnostics` and call `InspectAsync(instanceId, cancellationToken)`. Unconfigured access is denied. The store records access, denial, repair revisions and outcomes. Keep the data within the same retention boundary as the workflow. Inspection cannot release tickets.
3. For a pending close, restore access to the correct store and allow the current owner to reconcile. Fast checks back off for 1, 2, 4 and 8 seconds. Low-rate checks continue every 30 seconds. The provider looks for the matching receipt before attempting an exact close. A conflict remains blocked. Isolate a damaged restore and reconcile history before resuming. Restore the matching authority and checkpoint together. Restoring only checkpoint bytes can leave a workflow blocked, even if the original workflow had no protected work.
4. For a quarantined token, verify that **all** token-bound work has stopped or is fenced at the resource. Only then use `IDurableResourceLeaseRecovery.ConfirmProtectedWorkStoppedAsync` with that exact token and a stable, unique confirmation ID. A confirmation for a live scope is ineligible. On an uncertain reply retry the same ID. Recovery can finish an already accepted confirmation. It cannot invent one.

The existing resource sweep updates `orca.resource_pool.settlement.pending` and `.oldest`. Inspect `.checks`, `.duration` and `.age` for outcomes, check latency and duty age. The shared prefix is `orca.resource_pool.settlement`. A physical invocation and an unresolved effect can coexist. Do not sum those categories to estimate reserved units. Keep instance identifiers out of metric dimensions.

## Confirm a stop and observe repair

Save the protection token and confirmation ID together before the first call. After establishing that every operation under that token has stopped or is fenced, call the trusted recovery service. A timeout, cancellation or lost connection can interrupt the reply after the database has committed. Retry with the same pair to learn the outcome.

| Result | Meaning and action |
|---|---|
| `Released` | This call released the original reservation. A waiter may already hold the replacement tickets. |
| `AlreadyConfirmed` | An earlier call won. Keep its recorded ID. Replaying with another unused ID does not bind that ID. |
| `ConfirmationConflict` | The ID belongs to another token. Check the original request record before proceeding. |
| `NotConfirmable` | A live lexical scope still owns the grant. Wait for a valid lifecycle transition. |
| `TokenNotFound` | No eligible token was found. Check identity, ordinary release and retention before drawing conclusions about capacity. |

The provider records the accepted confirmation, releases the ticket group, promotes eligible waiters and records pending repair in one transaction. The workflow owner updates the checkpoint separately. During that interval a successful caller may still see `Quarantined` in diagnostics. A later owner can finish the update without replaying the release, changing the workflow's terminal outcome or touching the successor's tickets.

If a host dies before acceptance, recovery retains the quarantine and capacity until a trusted caller confirms. After acceptance, an eligible PostgreSQL or SQL Server worker can recover from the shared store without another call. InMemory needs the same surviving backing store. A process restart that loses that store also loses its evidence.

## Cut over to writer protocol 2

This change requires **a fresh, compatible store**. Drain the previous cohort, reconcile outstanding effects and capacity, isolate every old writer including callback and maintenance hosts, and keep a tested backup. Start one compatible cohort on the new store. PostgreSQL is the production storage target. SQL Server remains experimental. InMemory covers one shared development store.

Before any new admission, rollback can reactivate the isolated predecessor. After admission use compatible forward recovery or an isolated same-protocol restore. Reconcile all post-backup work, receipts and capacity before opening admission. Rotate the store identity with previous writers excluded and rebuild every provider handle. Retain original proof identities. Recovered owners must use fresh authority and cannot adopt late replies from a previous store. Do not mix protocols, modify proof records to clear a block, or downgrade a live store.
