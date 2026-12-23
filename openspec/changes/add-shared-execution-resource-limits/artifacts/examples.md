# Application examples for review

These sketches illustrate the [proposed contract](../design.md). Names and signatures are provisional. Implementation task 6 turns each case into a runnable consumer of packaged OrcaCore, with seed data, assertions, a failure switch and clean shutdown. The application owns the connection pool and business transaction. Orca admits each physical step execution.

## Bind at the point of use

```csharp
// A. Only this occurrence needs the database.
workflow.Then<CalculateTotals>()
        .Then<SaveOrder>().UsingResource(Resources.Orders)
        .Then<SendNotification>();

// B. Every use of this exact step requires the same resource.
[UsesResource("orders-db")]
public sealed class SaveInvoice /* existing named step contract */ { /* ... */ }
```

Define `Resources.Orders` once with `ExecutionResourceName.Create("orders-db")`. Both workflows share the same host entry. A matching A and B on one step spends once. Changing the key or class in A when B is present is an error. The host never has to enumerate steps.

```csharp
var catalog = ExecutionResourceCatalog.Create(resources =>
    resources.For(Resources.Orders).Distributed().MaxConcurrent(4)
             .MaxStarts(10, TimeSpan.FromMinutes(1)));
```

Assign the catalog to `DurableEngineHostOptions.ExecutionResources` on each participant in the same partition. Use `OnThisHost()` for Ephemeral. Four local slots on three hosts permit twelve concurrent bodies. Distributed scope allows four valid grants across all three. During partitions older bodies may still reach the database after their grant expires. Use idempotency for writes and explicit protection when any overlap is unacceptable.

If a definition references a missing key, dynamic registration returns `HostIncompatible` with the proposed `ExecutionResources` reason. Check its sorted issues before retrying registration. A failed startup batch installs no definitions. Fix the configuration before restarting workers.

For 20 seconds of calculation, 100 ms of saving and five seconds of notification, grant only for the save step. Checkpoint a serializable calculation result and use a stable write idempotency key. A retry of the save skips completed calculation. Verify notification starts after release. An unsplit step occupies one slot for its entire physical body. The [future adapter](../../add-managed-resource-integration/proposal.md) is excluded from v1.

## Choose one profile per resource

Each snippet is an independent example. Use the same host configuration across participants for a distributed budget.

### 1. Host-local orders

```csharp
resources.For(Resources.Orders).OnThisHost().MaxConcurrent(4);
```

Submit 10,000 orders and invoices to one host. Count actual concurrent bodies across both step types and require a peak of four under sustained load. A second host has four additional slots. Run with Ephemeral and Durable. Cancel one uncooperative body and verify it keeps its slot until return. Restart with fresh local counters. Use the next profile if that reset would violate a shared budget.

### 2. Distributed bank posting

```csharp
resources.For(Resources.Ledger).Distributed().MaxConcurrent(4);
```

Run three Durable hosts against a single governance partition. Post 64 transfers with eight first-attempt failures and deduplicate by transfer ID. Require 64 receipts, balanced accounts, four or fewer valid grants and zero active grants after drain. Repeat with one host killed in a transaction and a replacement started. Report possible continuing effects after loss of authority separately. Verify unrelated work progresses while capacity is full.

### 3. Ten starts total in a rolling minute

```csharp
resources.For(Resources.Carrier).Distributed()
         .MaxStarts(10, TimeSpan.FromMinutes(1));
```

Submit 11 label requests simultaneously. Admit ten at time zero. The eleventh waits until exactly 60 seconds even if all ten bodies return early. An authorized retry also costs one start. A lost reply to the same admission costs nothing extra. No concurrency cap applies here. To limit actual API requests, keep each step to one request and account separately for client retries.

### 4. Ten starts per logical lane

```csharp
resources.For(Resources.Importer).Distributed().MaxConcurrent(4)
         .MaxStartsPerLane(10, TimeSpan.FromMinutes(1));
```

With four lanes and short calls, verify up to 40 starts in a rolling minute, at most ten in each lane and one active body per lane under healthy execution. Replace a worker and retain the same four histories. Simulate an exhausted lane while another is free. These lanes have no affinity to a pooled SQL connection. A genuine per-session quota requires an integration that can observe a stable session.

### 5. Combined limit and slow class

```csharp
resources.For(Resources.Orders).Distributed().MaxConcurrent(4)
         .MaxStarts(10, TimeSpan.FromMinutes(1))
         .ForClass("slow").MaxConcurrent(2);

workflow.Then<RebuildInvoice>().UsingResource(Resources.Orders, "slow");
```

Queue slow rebuilds, regular saves and unrelated notifications. Two slow plus two regular, or four regular, may run. The third slow request waits even with a free shared slot. A later regular request may use that slot. Verify no partial charge on either denial. Removing the class ceiling gives the plain four-concurrent, ten-starts-total example. Show a separate export dependency with its own two-slot key alongside four order slots. Independent resources may then run six bodies.

### 6. Advanced allocation for urgent claims

Use the proposed [policy extension](../design.md#6-keep-advanced-policy-code-outside-authority). The immutable input includes the candidate class, free capacity, bounded class demand, decision time and revision. The following is decision pseudocode.

```text
if class is standard and urgent demand > 0 and free slots == 1
   and oldest standard request has waited less than 5 seconds
    WaitForChange(capacity or demand, min(1 second, 5 seconds - oldest standard age))
otherwise
    Eligible(1 second)
```

Declare both classes without imposing additional ceilings. The configuration digest identifies the agreed policy inputs, including its five-second threshold.

```csharp
var claims = resources.For(Resources.Claims).OnThisHost().MaxConcurrent(4);
claims.ForClass("standard");
claims.ForClass("urgent");
claims.WithPolicy("claims-priority", 1, configurationDigest, policy);
```

Release a slot with both classes queued, cancel the urgent claimant before it enters and verify the standard request wakes. Keep urgent demand high in a second run. Once the oldest standard request has waited five seconds it regains normal queue priority. Require the same policy version on all participants. Race the decision against a changed revision, then inject a policy exception. Check re-evaluation, diagnostics, bounded recovery and zero extra charges. No application code runs under provider locks.

### 7. When ordinary admission is insufficient

A render farm accepts a remote job and keeps using a licensed GPU after the submitter dies. Releasing on step return or permit expiry could exceed the license. Demonstrate the existing protected path with `AcquireResources`, a stable remote job ID and a trusted outcome reader. Lose the submit reply and show the unresolved obligation. Reconcile from verified rejection or confirmed terminal settlement according to the protected contract. Show the operator view before and after reconciliation. Never infer safe release from a worker timeout. Keep this sample separate from ordinary bindings and use the [#77 controls](qualification.md) to guard that distinction.
