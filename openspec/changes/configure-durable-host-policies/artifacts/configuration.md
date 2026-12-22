# Durable operator reference

The implementation at `9f06dbd4` supports these settings. For a new installation follow the [worker guide](../../../../docs/developers/durable-worker.md) and check the installed package version. All values are per registered worker host and fixed until restart. Existing valid callers can omit the policy.

## Registration surface

Add both members below to the existing `DurableEngineHostOptions` declaration in the matrix. `WorkflowEventFailureLimit` already exists in code. Keep the [four grouping declarations](../../bound-durable-continuation-grouping/artifacts/contract.md) on the outer type. Add `DurableHostPolicyOptions` in namespace `OrcaCore.Hosting`, assembly and package `OrcaCore.Durable.Hosting`. Initializers specify observable defaults. Reference shared internal definitions in implementation.

```csharp
// Members of DurableEngineHostOptions
public int WorkflowEventFailureLimit { get; init; } = 5;
public DurableHostPolicyOptions OperatingPolicy { get; init; } = new();
```

```csharp
public sealed class DurableHostPolicyOptions
{
    public TimeSpan OutboxPumpInterval { get; init; } = TimeSpan.FromSeconds(1);
    public int OutboxPumpBatchSize { get; init; } = 100;
    public TimeSpan OutboxClaimLeaseDuration { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan ContinuationPumpInterval { get; init; } = TimeSpan.FromSeconds(1);
    public int ContinuationPumpBatchSize { get; init; } = 100;
    public TimeSpan ContinuationClaimLeaseDuration { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan ExpiredOwnerScanInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ContinuationDrainTimeout { get; init; } = TimeSpan.FromSeconds(25);
    public int ContinuationMaxDriveAttemptsBeforePark { get; init; } = 5;
    public TimeSpan ContinuationInitialFailureBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public int MaxCommandsPerSegment { get; init; } = 64;
    public TimeSpan MaxSegmentDuration { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan TimerSweepInterval { get; init; } = TimeSpan.FromSeconds(1);
    public int TimerSweepBatchSize { get; init; } = 100;
    public TimeSpan TimerClaimLeaseDuration { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan OperationalSweepInterval { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan StuckDetectionThreshold { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan TransientFailureBackoff { get; init; } = TimeSpan.FromSeconds(1);
}
```

## Inclusive limits and effects

`Count` means 1 through `Int32.MaxValue`. `Duration` means 1 through 4,294,967,294 whole milliseconds. Use the common finite .NET timer range for this new surface so timeouts never silently round, become infinite or require timer slicing. Narrower ranges below take precedence. Other existing options retain their own rules. These are representability limits. Production choices need workload evidence.

| Property | Default | Range | Consumer and tuning effect |
|---|---:|---|---|
| `OutboxPumpInterval` | 1 s | Duration | Lifecycle, workflow-event and hosted DAG child and ready loops. Lower for less idle dispatch delay at higher query load. |
| `OutboxPumpBatchSize` | 100 | Count | Per outbox request, independently for each loop. Larger batches may leave later deliveries waiting under lease. |
| `OutboxClaimLeaseDuration` | 5 min | Duration | Each new claim on those lanes. Allow for queueing and the slowest dispatch before expiry. |
| `ContinuationPumpInterval` | 1 s | Duration | Periodic ordinary discovery, promotion, inbox and backlog sweep. Wakeups and refill can act sooner. |
| `ContinuationPumpBatchSize` | 100 | Count | Base caller bound for ordinary discovery, recovery, promotion and inbox individually. Smaller batches can increase reads. |
| `ContinuationClaimLeaseDuration` | 5 min | Duration | New ordinary continuation claims including grouped and compatible fallback reads. Short values may cause overlapping attempts. |
| `ExpiredOwnerScanInterval` | 5 s | 1–5,000 ms | Independent scan tick. Keep the document 11 upper bound. Faster discovery costs database work and never overrides an owner. |
| `ContinuationDrainTimeout` | 25 s | 1–4,294,963,294 ms | From first stop signal to cancellation of remaining entered work. Leave four more seconds for conditional cleanup and additional host margin. |
| `ContinuationMaxDriveAttemptsBeforePark` | 5 | Count | Consecutive attributable failures at one unresolved position. One quarantines on the first such failure. |
| `ContinuationInitialFailureBackoff` | 1 s | 1–60,000 ms | First delay, doubles up to 60 s. Higher values slow repeated attempts and reduce churn. |
| `MaxCommandsPerSegment` | 64 | 1–64 | Hard command-admission ceiling. Smaller values increase yields and checkpoint work. Independent decision ceiling retained. |
| `MaxSegmentDuration` | 30 s | Duration | Admission deadline between commands or steps. Longer values permit longer normal visits. Running code can overrun. Allow time for mandatory provider checks before the first command. |
| `TimerSweepInterval` | 1 s | Duration | Lower to reduce idle detection delay for due timers. No change to due time. |
| `TimerSweepBatchSize` | 100 | Count | Per fenced due-timer read. Smaller values can increase lag during bursts. |
| `TimerClaimLeaseDuration` | 5 min | Duration | Per new timer attempt. Include time spent behind other timers in a batch. |
| `OperationalSweepInterval` | 1 min | Duration | Operational observations and scoped reservation recovery sweep. Increasing it can delay maintenance. |
| `StuckDetectionThreshold` | 5 min | Duration | Inactivity for hosted statistics and associated diagnostics. Lower values may flag healthy long-running work. Explicit requests remain independent. |
| `TransientFailureBackoff` | 1 s | Duration | Cancellable pause after a failed guarded service cycle, including hosted DAG loops using that boundary. Unrelated to persisted attempt eligibility. |

Reject a null policy with `ArgumentNullException` naming `OperatingPolicy`. Reject invalid values with `ArgumentOutOfRangeException` naming the member. Reject conflicting worker profiles with `InvalidOperationException` even if their effective limits coincide. Validate before changing registrations. At runtime, compute with checked or saturating arithmetic and allocate in proportion to actual work. Guard clock arithmetic at use. If a timestamp is unrepresentable, fail the operation before persisting an invalid date, report via the existing failure path and preserve recovery.

## Related settings

- Grouping owns worker concurrency W (8), per-visit record cap K (3), pump-wide supplemental allowance E (4) and per-read cap B (8). W, K and B are positive Int32 values. E is nonnegative and W + E must fit in Int32. E = 0 or K = 1 disables extras. Read the [grouping guide](../../bound-durable-continuation-grouping/artifacts/configuration.md) for negotiation, fallback and arithmetic.
- In the combined design the grouping guide's hosted caller ceiling of 100 becomes the **default** `ContinuationPumpBatchSize`. B alone cannot raise it. Ordinary reads still use the smaller of B and the current caller allowance, including any smaller fair share. W and E remain aggregate limits. B never constrains timers, recovery, inbox, promotion or external dispatch.
- Required shared work uses min(configured, 32) commands and min(configured, 1 s). Follow-ups use the same time limit and additionally admit at most one command each. A visit allows up to three follow-ups, two dispatch opportunities and one immediate retry admission, subject to earlier yields. Keep required settlement intact. Path and exact step-type limits, resource pool review times and DAG node concurrency remain separate.
- `WorkflowEventFailureLimit` is a positive Int32, default 5. It is saved with new external workflow publications. A changed continuation threshold never changes this limit or inbox retry state.
- Measure time to the first admission, including provider round trips. A valid but undersized deadline can expire before any command on every visit. Watch for repeated budget exhaustion without a committed advance. Raise the budget and restart or use another eligible worker with enough time. If the shared cap binds, reduce decision latency. A retryable wake survives exhaustion.
- Execution grants, physical settlement and workflow timeouts remain independent. Provider time governs durable retry dates and eligibility. Polling and admission settings cannot promise a completion deadline.

## Registration example after both changes

Call after registering a supported provider on `services`. Values illustrate a deployment whose claim-to-settlement tail is well below 90 seconds. They are not general tuning recommendations.

```csharp
using System;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore;
using OrcaCore.Hosting;

static class WorkerConfiguration
{
    public static void Register(IServiceCollection services)
    {
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new()
            {
                MaxConcurrentExecutionPathsPerInstance = 4,
                StepThrottles = []
            },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("orders"),
                Pools = []
            },
            WorkflowEventFailureLimit = 5,
            ContinuationWorkerConcurrency = 8,
            ContinuationMaxRecordsPerInstance = 3,
            ContinuationExtraRecordLimit = 4,
            ContinuationMaxRecordsPerClaim = 8,
            OperatingPolicy = new()
            {
                ContinuationPumpBatchSize = 20,
                ContinuationClaimLeaseDuration = TimeSpan.FromSeconds(90),
                TimerClaimLeaseDuration = TimeSpan.FromMinutes(2),
                MaxCommandsPerSegment = 24
            }
        });
    }
}
```

## Rollout and rollback

1. Check duplicate registrations including the event limit. Start with defaults. Measure per-lane claim age, late or repeated attempts, timer lag, retry volume, CPU, database calls, sibling wait and stop duration. Compare like workloads.
2. Tune one family at a time. Allow lease headroom for pauses and storage latency. Expect redelivery after expiry and use idempotent external handlers. Coordinate the outer shutdown timeout with drain plus four seconds and host overhead. The default 25 + 4 seconds leaves only one second within a 30-second host budget.
3. Restart workers. Existing leases and retry timestamps keep their recorded values. A new threshold applies on the next attributable failure. Use consistent retry policy across workers for predictable results. Verify mixed-version compatibility before activating grouped reads.
4. Restore defaults and restart to roll back policy. No store edits, early releases, automatic redrive or forced reactivation. Disabling extras does not relax compatibility checks for old binaries.
