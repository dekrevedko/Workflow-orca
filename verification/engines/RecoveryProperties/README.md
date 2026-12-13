# Durable recovery properties

The [Lean comparison](../../lean/DURABLE.md) also exercises this runtime fixture with fixed restart boundaries.

Run this standalone FsCheck 3.6.0 pilot from the repository root with the SDK selected by `global.json`.

```powershell
dotnet run -c Release --project verification/engines/RecoveryProperties
dotnet run -c Release --project verification/engines/RecoveryProperties -- --replay 971 31729
dotnet run -c Release --project verification/engines/RecoveryProperties -- --negative-control
dotnet run -c Release --project verification/engines/RecoveryProperties -- --negative-control --replay 10583536689520296826 7831668272599417759 12
```

The default seed runs 500 generated scenarios. Each runs the same workflow through two independent in-memory provider instances. One runtime executes the entire scenario, and the other is replaced before ingress, after the first wait match commits, or after the retry timer is scheduled. The replacement registers the same definition with a fresh runtime, driver, and step service provider and reopens the same instance through the original provider ports.

The independent expectations cover the waiting checkpoint, the unconsumed match in its subsequent tail, and atomic wait consumption and retry scheduling. A manual clock makes the persisted timer due so it can be claimed and fired through production ports. The first attempt must see the original resume event, the second must retain the operation identity without another resume envelope, and duplicate ingress must leave the second wait active. Generated cases either complete through a second event or cancel the second wait. Both paths check the terminal projection, committed facts, inbox state, and idempotent start before comparing the normalized fact sequence across runs.

The negative control withholds timer delivery from the replacement runtime. It exits with code 1 because that runtime cannot reach the second wait. With the default seed, FsCheck shrinks the case to replacement after timer scheduling, a one-second retry delay, one duplicate ingress, and completion. Supply the seed, odd gamma, and optional size reported by FsCheck to replay a run or a specific failure.

The pilot uses the process-local development provider and recreates the runtime over its retained state. It exercises orderly handoff at committed boundaries. Database restart, crash recovery during a commit, and forced checkpoint compaction are outside its scope.
