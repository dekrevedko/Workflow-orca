# Ephemeral wait ownership properties

This standalone FsCheck 3.6.0 pilot runs sequential command traces against the production ephemeral instance and its routing index. From the repository root, use the SDK selected by `global.json`.

```powershell
dotnet run -c Release --project verification/engines/WaitProperties
dotnet run -c Release --project verification/engines/WaitProperties -- --replay 971 31729
dotnet run -c Release --project verification/engines/WaitProperties -- --negative-control
dotnet run -c Release --project verification/engines/WaitProperties -- --negative-control --replay 10583536689520296826 7831668272599417759 12
```

The default run checks 500 traces with seed 12345 and gamma 67891. Supply the initial seed and odd gamma to replay a run. To replay a single failing case, add the size to the seed and gamma from FsCheck's last-step report. The shrinker deletes contiguous command ranges. The negative control changes a consumed event's ID before redelivery and should exit with code 1. For the default seed it shrinks to `register(0) -> deliver(1) -> register(0) -> deliver(1)` with a continuation-delivery mismatch on the last step.

The trace has two instances sharing one definition, event contract, and correlation ID. Each generated trace exercises successful registration, rejection by both the current owner and a peer, consumption, reuse by the same instance, same-instance redelivery, and reuse by the peer. A generated suffix mixes registrations and deliveries. After each command, an independent single-owner model and per-instance delivery histories check the registration result, active wait identity, correlation reservation, and continuation deliveries.

This exercises sequential cases of WOP-002, WOP-004, and WOP-009 from the [wait ownership crosswalk](../../tla/wait-ownership/crosswalk.md). Delivery without an owner is skipped to keep the fragment within active-wait ingress. The pilot accesses production internals through the existing test friend assembly. Its scope is a single routing key and successful continuations that return immediately. Timers, races, cancellation, rollback, retained-event eviction, public ingress, and temporal guarantees are outside this pilot.
