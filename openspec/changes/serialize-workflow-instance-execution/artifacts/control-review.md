# D06 controls and concurrency checks

Task 6.2 has passing D06 controls and an open strict-scheduling result. These are scoped verification results, separate from release approval.

## Delivery and stop controls

SDK 10.0.403, xUnit v3, serial execution. The production inputs at `c2ee4409`, `a8a5580a` and `460d0e4b` were identical. Each negative build replaced one product file through an isolated MSBuild compile item. The same tests ran intact before and after. The D06 case names matched the reviewed inventory after decoding xUnit XML quotation escapes. No historical pins were rewritten.

| Fault introduced | Failing assertions | Failures / run |
|---|---|---:|
| Start the provider attempt sequence at 2 | Both stop schedules observed a gap at attempt 1 | 2/7 |
| Request a preceding attempt disposition before the valid mark | Both stop schedules observed an unapplied disposition | 2/7 |
| Ignore the stored attempt at disposition | Expired owners could dispatch both `continue` and `workflow-event` after reassignment | 2/4 |
| Ignore admission after claim preparation | `StopDuringClaimPreparation` saw a forbidden claim | 1/7 |
| Also ignore admission after the inbox sweep | Both stop schedules saw a forbidden claim | 2/7 |
| Drop admission while waiting behind recovery | `StopReleasesClaimWaitingBehindRecoveryWithoutStartingItsBody` observed bodies [1, 2] instead of [1] | 1/4 |
| Omit lifecycle records from the atomic append | `TerminalCleanup` and the configured internal dispatcher lost publications | 2/7 |

All 12 failures were expected. The other 31 mutant rows passed. Intact results were 7/7 Hosting InMemory and adjacent cases, 47/47 Durable and 4/4 claim and drain cases. The separate `c2ee4409` D07 run passed all 10 relational D06 rows in its 177/177 TRX. Hosted policy and PostgreSQL interrupted batch drain passed 5/5. The two historical bridge rows were outside this check. Local evidence under `owner-process/d06` includes the input hashes, substitutions and XML. The verified manifest SHA-256 is `925a354c422793ee767671658d45a0daab1a1d4ac0df20aa8b6a75a8193673ed`.

## Model and scheduling boundaries

Core concurrency passed 18/18, including the omitted epoch and dropped wake controls. The two finite explorations visited 1,217 and 488 states with 3,419 and 956 transitions. Intact Hosting, claim and Core groups passed again on `1b0bc599` with the test adapters.

## Final engine run and diagnostic limits

The candidate used `e04e9085` with the verification adapters and the test-only `CertificationClaimAdapter`. No product file changed. Local input hashes are in `owner-process/d06/combined-overlays.log`. SDK 10.0.403 used two logical processors.

* `Invoke-EngineChecks.ps1 -Suite Properties` passed 3,800 FsCheck histories. All 10 negative controls failed and shrank at their expected assertions. Native full-runtime starts passed 100 histories. Counting a duplicate wait registration shrank to two starts. The lease harness now advances the provider clock and rejects expired dispositions before reassignment. The competing continuations settle before the second lease expires, then claim and complete only the winning timer with its captured identity. This run used InMemory. The runner log SHA-256 is `641766149efc6f529f491f8fd25cc3703da1da0903271fcf91cc598ee4c6908b`.
* `Invoke-CoyoteProbe.ps1` passed on an isolated source snapshot. Coyote 1.7.11 replayed the seeded fault and covered **925 strict fair paths**. These comprised 100 binding and hub races, 100 confirmation, 200 policy, 50 stale retry, 50 stale release, 25 lane, 100 wait arbitration, 100 queued shutdown, 100 cancellation and 100 capacity paths. Both candidates read an absent key before competing at the actual provider. The two winners occurred 47 and 53 times. The missing-binding control admitted both starts. This focused race covers the store and notification hub. The retained full-runtime `--schedule-runtime` diagnostic failed on unsupported `ExecutionContext.Capture` inside the durable lane.
* Queued shutdown must win when both submissions await the same resident reader. The native CLR verified complementary cuts with ten-second guards. Of 100 free races, 89 committed the continuation first and 11 stopped first. The evicted-lane and suspended-callback witnesses passed. Another 100 runs waited for the production settlement signal and host drain after the continuation committed. The runner log SHA-256 is `d16eeb8385e5a1f598b703af4c8ae606084f28286390e649840c8ac74facebbb`.

**Strict post-commit shutdown remains unresolved.** Three explicit diagnostics on the same rewritten binaries failed outside the passing set. `shutdown-polling` exhausted 100 polls at iteration 27 with four pending obligations. After instance settlement, `shutdown-committed` exhausted 100 polls at iteration 79 with two pending. `shutdown-drain` reported a controlled deadlock waiting for host drain at iteration 8. A separate strict suspended-callback experiment reached unsupported `CancellationTokenSource.CancelAsync`. These results cannot establish an ordinary CLR deadlock. Traces remain under `owner-process/d06/final-engine`.

## Standalone production mutations

`python -B verification/engines/check_mutations.py <scratch>` detected **13/13** faults against committed inputs at `e3716482`. The archive includes ProviderCertification, its linked DAG probe, TestSupport and BehaviorContracts. PR filters and the PowerShell change record cover those inputs. No project reference changed. SDK 10.0.403 used two logical processors.

* All ten intact FsCheck baselines passed 500 histories each. The expected failures covered duplicate registration, deduplication, rollback, wait identity, retention pinning, stream version, stale mark, stale release, missing timer and early timer. Substituting the live attempt at each individual disposition retained expiry checks and exposed `RetryOld` and `ReleaseOld` succeeding on attempt 2. The timer mutation advanced only the due predicate by one second.
* The lane, capacity and queued shutdown baselines completed 25, 100 and 100 strict fair paths respectively. Each mutant produced its named assertion. Bypassing the ordinary lane left control admission intact.
* After the DAG fixture changed at `3d1b2f22`, the affected AppendProperties pair passed again with 500 intact histories and the expected missing version conflict at version 1. Both runs used InMemory. The pair does not exercise the DAG fixture.

The two `results.json` files under `owner-process/d06/mutations` include archive paths, revision, runner hash and source hashes. Their SHA-256 values are `01a1cd3fe3fc316f2c9427c58852789d91d761534dee0f551617f7ff640d509a` for the full run and `54220fcf1565bcd44b7ae67cc3d5ebcfb488fc5a00fad29fdcb22c04634d2ac2` for the append repeat.

## Independent review of strict post-commit shutdown

**The drain trace reached stable zero.** The evidence points to a Coyote 1.7.11 scheduling limitation at `Task.WhenAny`. Strict post-commit shutdown remains unqualified. In an isolated archive of `c32998ab`, the reviewer recorded host lease identifiers, acquisition sites, releases and observer task states. Replaying the original three traces with strict control reproduced each failure.

| Replay | State at the failed observation |
|---|---|
| `shutdown-polling` | The 100 polls ended before instance settlement. The stop worker, its instance work, lane reader and control enqueue still held host leases. |
| `shutdown-committed` | The 100 polls ended after `FinalSettlement`. The stop worker and `StopInstanceAsync` still held host leases. Instance settlement can precede the final host release in `EphemeralInstanceLifetime.WorkLease.Dispose`. |
| `shutdown-drain` | All 23 host leases returned. The stop worker finished, the ledger was done and no fault was recorded. The final pulse successfully completed the exact signal observed in `EphemeralHostLifetime.ObserveAsync` at line 200. Both that signal and the combined task reported `RanToCompletion` after replay. The interrupt was pending. The observer never reached the statement after the await. |

The two polling budgets cannot establish a lost lease. The following test body used the existing strict probe runner with seed 17 and a 200-path bound. It calls no workflow code.

```csharp
RunStrictProbe("mini", 200, async () =>
{
    var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var stopped = Task.Run(() => { signal.TrySetResult(); });
    var winner = await Task.WhenAny(signal.Task, never.Task).ConfigureAwait(false);
    Specification.Assert(winner == signal.Task, "wrong winner");
    await stopped;
});
```

Coyote reported the same deadlock on path 2 and reproduced it from the two-decision trace. A control awaiting `signal.Task` directly passed 200/200 strict fair paths. The intact native post-commit test passed 100/100 runs. In a separate native experiment the reviewer held the worker before its final release until the observer had armed the combined wait. All 100 runs verified the wake and drained under the existing ten-second guards. These bounded results do not rule out unrelated shutdown races.

The logs and rewritten diagnostic copies are under `owner-process/d06/drain-c329`. SHA-256 values are `936e46c4c4c713a6f92a5484d460db498aeb69727dc3b760750b5b2fece22b29` for `signal/shutdown-drain.out`, `825c163b15e5d0e098194de49f4bf26df48b5e0ce0ae65aae472607e15c03540` for `mini/mini-repeat.log` and `87f831c59a0a8c3c4fdc2dcc5a46551e413d5e194c490142cede150b0fb1c161` for `mini-native.log`.
