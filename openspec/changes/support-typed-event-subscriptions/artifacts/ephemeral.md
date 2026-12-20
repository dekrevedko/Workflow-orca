# Ephemeral subscription qualification

This run used the implementation worktree on top of `61d669a4`, .NET SDK 10.0.403, Release, and `DOTNET_PROCESSOR_COUNT=4` on Windows. The full Ephemeral suite passed 739 of 739 tests with zero skips. This includes 14 subscription tests in [SubscriptionRoutingTests.cs](../../../../tests/OrcaCore.Engine.Ephemeral.Tests/Execution/SubscriptionRoutingTests.cs), plus the existing owner, shutdown, retention, direct delivery and correlation suites.

A focused rerun of the same binaries passed all 14 subscription tests with zero skips.

## Reproduction

Run these commands from the repository root. The local qualification run used an isolated artifacts directory, the same directory for restore and build, and a TRX logger.

```powershell
$project = 'tests/OrcaCore.Engine.Ephemeral.Tests/OrcaCore.Engine.Ephemeral.Tests.csproj'
$env:DOTNET_PROCESSOR_COUNT = '4'
dotnet test $project -c Release --disable-build-servers --logger 'trx;LogFileName=ephemeral.trx'
dotnet test $project -c Release --no-build --filter 'FullyQualifiedName~SubscriptionRoutingTests'
```

## Observed behavior

| Requirement | Evidence |
| --- | --- |
| EV-070 and AC-660 | Four jobs parked on one typed family and key all resumed. A different key and a later start were excluded. Each selector saw detached initial state once. A failed selector exposed no registration. Successful Init activated a passive interest before a slow first step. |
| EV-071, EV-072 and AC-661 | An exclusive reply required a live local waiter. Without it no observer received a copy. All versions of the reply definition were excluded from the observers. Exact delivery could not take a shared wait. A retry preserved membership. Changed cause, bytes, nominal type or reply definition conflicted. An unregistered reader failed before publication. |
| EV-022, EV-051 and AC-662 | Buffered members were delivered in acceptance order across correlations. The first step could read the verified concrete type and approved family. Lookalikes failed. The next step saw no event. A timeout failed with `WF-WAIT-TIMEOUT`. An earlier cancelled timer could not dismiss a successor occurrence. |
| EV-072 and AC-662 | One long-lived consumer settled 4,097 events. An unrelated empty acceptance succeeded. A recent replay stayed duplicate. An evicted replay was accepted again. An older unresolved receipt remained protected. A full 1,024-copy queue drained in order. Four full targets filled all 4,096 unresolved slots. Further unique admission failed until terminal disposition released capacity. |
| EV-072, MG-080 and AC-663 | Cancellation before acceptance created no receipt. Cancellation after publication stopped the caller while delivery finished. A held owner lane let a sibling finish independently. Terminating the held target retired only its own copy. Concurrent readers observed the complete prior family wait or the successor status. The host drained pending pins on shutdown. |
| OB-020 and OB-090 | A BCL meter listener on `OrcaCore.Engine.Ephemeral` checked pending count, oldest local admission age and undeliverable copies without identity labels. The instrument catalog includes consumed copies and capacity failures. |

## Local timings

| Exercise | Measured elapsed time |
| --- | ---: |
| One event, four parked recipients | 0.67 ms |
| One event, 1,024 parked recipients after rejection at 1,025 | 173.62 ms |
| 4,097 sequential acceptances and settlements in one live instance | 1,490.65 ms |

Each value is one elapsed-time observation from the full suite on a shared machine. The fanout measurements include waiting for the target owner turns and exclude workflow startup. The sequential measurement includes building each inbound event. These observations give no production throughput or tail-latency guarantee.

Ephemeral delivery uses an internal, process-local route. Restart loses all receipts, subscriptions and pending work. These tests cover the Ephemeral portions of tasks 2.3, 3.4, 3.5, 4.1 and 4.3. Durable provider recovery, real broker behavior, generated/AOT consumers, independent review and final single-revision qualification have separate evidence.
