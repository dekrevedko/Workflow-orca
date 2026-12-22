# Configuring Durable continuation grouping

The [adopted contract](contract.md) is implemented on this branch. See the [worker guide](../../../../docs/developers/durable-worker.md) for the full policy, [measured costs](performance.md) and [compatibility checks](scheduler-results.md) before deployment.

## Choose the limits

A continuation is a durable reminder to revisit a workflow. One instance may have several reminders but needs only one worker for a visit. Settings apply to one Durable pump on one host, shared by concurrent callers. All three built-in providers use the same values. Store policy still determines whether a record is eligible.

| Property on `DurableEngineHostOptions` | Default | Valid values | What it limits |
|---|---:|---|---|
| `ContinuationWorkerConcurrency` (W) | 8 | 1 through Int32.MaxValue − E | Concurrent worker slots for ordinary visits and expired-owner recovery together |
| `ContinuationMaxRecordsPerInstance` (K) | 3 | 1 through Int32.MaxValue | Records for one workflow in a single visit |
| `ContinuationExtraRecordLimit` (E) | 4 | 0 through Int32.MaxValue − W | Supplemental leased records shared by all grouped visits on this pump |
| `ContinuationMaxRecordsPerClaim` (B) | 8 | 1 through Int32.MaxValue | Returned records per ordinary continuation read, subject to the caller's smaller batch limit |

With defaults, eight workers can hold at most twelve records locally. A single read returns at most eight. With one free worker, two extra permits and three due records for the oldest eligible key, one read can bring all three into one visit. With two workers and two eligible instances, both get a first record before either gets extras. A smaller per-read limit can require several reads to fill the worker pool. The existing hosted caller batch ceiling is 100. B above 100 cannot raise that ceiling. A ready recovery turn can reduce it further. W does not cap inline workflow advancement.

The local count includes reservations and visits through cleanup. It excludes unresolved leases left in storage after crashes or lost replies. Four hosts with defaults have four independent budgets. A larger W never permits competing execution owners for one instance. These settings leave step parallelism, retry counts, timers, activation repair, lease durations, structured branches, external messages and DAG scheduling unchanged.

## Register programmatically

Use the existing typed registration. The following helper accepts a service collection with the chosen Durable provider registered. It uses an empty resource pool catalog for a workflow without resource leases. Keep the application's existing pools, throttles, workflows and dispatcher registrations.

```csharp
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Hosting;
using OrcaCore;

static class DurableRegistration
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
            ContinuationWorkerConcurrency = 8,
            ContinuationMaxRecordsPerInstance = 3,
            ContinuationExtraRecordLimit = 4,
            ContinuationMaxRecordsPerClaim = 8
        });
    }
}
```

The host validates immediately and copies all four values. Out-of-range limits throw `ArgumentOutOfRangeException` naming the property, including `ContinuationExtraRecordLimit` when W + E exceeds Int32.MaxValue. A repeat with identical options is idempotent. A different declared value conflicts even if another cap currently hides its effect. Read environment settings into application-owned values and pass typed integers. There is no automatic configuration binding or live reload. Restart the host to apply a change.

## Tune and roll back

| Observation | First action | Check after the change |
|---|---|---|
| Several due records per key, repeated terminal reads | Test a larger K while E and B leave headroom | Visits per output, SQL time, memory and sparse-key latency |
| Most workers free but each read brings too few keys | Check B, the caller's limit, worker eligibility and backlog | Distinct keys per read and p95 entry delay |
| More leases than desired during disruption | Lower E first | Outstanding attempts, time to recovery and settlement failures |
| Retry entry delayed with available capacity | Check source rotation, locked prefixes and capability mismatch | Recovery progress, deadlines and competing workflows |
| One record per workflow or an unadvertised decorator | Verify the actual claim path before tuning | No supplemental selection through an unaware wrapper |

Change one value at a time on a canary. Compare the [qualification counters](verification.md) with the same workload. Record CPU separately from database time. Treat the counts as limits rather than performance targets. Large limits can increase memory pressure, lock time and the number of records waiting for lease expiry.

K = 1 or E = 0 prevents supplemental selection. For a single record per visit across both negotiated and fallback paths set K = 1. B = 1 independently restricts reads to one record. An older store or unadvertised wrapper may return duplicates. The pump reserves one worker per possible row while preparing the batch, then releases duplicates and unused permits before dispatch. Only one attempt per key proceeds. This path uses no supplemental permits. For a conservative canary use W = 8, K = 1, E = 0 and B = 8. Before running different versions together or rolling back, verify PR-080 storage compatibility and live-claim exclusion for existing rows and future writes. The PostgreSQL continuation-only probe excluded competing readers in all six [tested cases](scheduler-results.md#process-loss-and-rollout). The tested older SQL Server reader could overlap on untagged and tagged rows for the same stream. Require matching tagged records for that combination. If legacy rows lack that proof, drain and fence incompatible workers and writers first or perform a verified migration. A smaller batch cannot repair missing identities. For compatible binary rollback drain and restore the previous packages and application configuration together. The grouping change introduces no new storage format and requires no manual acknowledgement.
