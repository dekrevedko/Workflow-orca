# Ephemeral wait ownership properties

This standalone FsCheck 3.6.0 pilot runs sequential command traces against the production ephemeral instance and its routing index. From the repository root, use the SDK selected by `global.json`.

## Registration and consumption

```powershell
dotnet run -c Release --project verification/engines/WaitProperties
dotnet run -c Release --project verification/engines/WaitProperties -- --replay 971 31729
dotnet run -c Release --project verification/engines/WaitProperties -- --negative-control
dotnet run -c Release --project verification/engines/WaitProperties -- --negative-control --replay 10583536689520296826 7831668272599417759 12
```

The default run checks 500 traces with seed 12345 and gamma 67891. Supply the initial seed and odd gamma to replay a run. To replay a single failing case, add the size to the seed and gamma from FsCheck's last-step report. The shrinker deletes contiguous command ranges. The negative control changes a consumed event's ID before redelivery and should exit with code 1. For the default seed it shrinks to `register(0) -> deliver(1) -> register(0) -> deliver(1)` with a continuation-delivery mismatch on the last step.

The trace has two instances sharing one definition, event contract, and correlation ID. Each generated trace exercises successful registration, rejection by both the current owner and a peer, consumption, reuse by the same instance, same-instance redelivery, and reuse by the peer. A generated suffix mixes registrations and deliveries. After each command, an independent single-owner model and per-instance delivery histories check the registration result, active wait identity, correlation reservation, and continuation deliveries.

This exercises sequential cases of WOP-002, WOP-004, and WOP-009 from the [wait ownership crosswalk](../../tla/wait-ownership/crosswalk.md). Delivery without an owner is skipped to keep this trace within active-wait ingress. This trace has a single routing key and successful continuations that return immediately.

## Buffered continuation rollback

```powershell
dotnet run -c Release --project verification/engines/WaitProperties -- --rollback
dotnet run -c Release --project verification/engines/WaitProperties -- --rollback --replay 971 31729
dotnet run -c Release --project verification/engines/WaitProperties -- --rollback --negative-control
dotnet run -c Release --project verification/engines/WaitProperties -- --rollback --negative-control --replay 10583536689520296826 7831668272599417759 12
```

Each rollback trace buffers an event before registration and generates its event ID, one to six failed continuation attempts, and one to six redeliveries after success. After each injected failure, the trace checks that the original active wait and its reservation remain and that a peer cannot claim the key. The successful retry must take the original event from the mailbox without resubmission, clear the wait, and release the key. After reuse, the successor detects a leftover mailbox entry or an incorrectly accepted redelivery.

The rollback control invokes the production commit operation before the injected fault escapes, modeling consumption on failure. It exits with code 1 because the original wait is absent after the first failed attempt. With the default seed, FsCheck shrinks the generated inputs to event 0, one failing continuation, and one redelivery.

The rollback property exercises the pre-commit, buffered-event case of WOP-006. Both properties access production internals through the existing test friend assembly. Their scope excludes successor registration inside a failing continuation, timers, races, cancellation, retained-event eviction, public ingress, and temporal guarantees.
