# Ordinary execution admission

This bounded model covers [task 3.1](../../../openspec/changes/add-shared-execution-resource-limits/tasks.md) and the [admission contract](../../../openspec/changes/add-shared-execution-resource-limits/design.md). It checks the design independently of the C# implementation. It does not enable a host policy or certify a provider.

## Bounds and assumptions

Two workflows contend for a budget with one slot and one start per tick. Dispatches 1 and 3 represent distinct physical authorizations for the same logical attempt. Dispatch 2 is independent. The first two dispatches share a host. Dispatch 3 runs on a replacement host. In the distributed configuration all three share one budget. In the local configuration the replacement owns a fresh budget.

- A tick advances one whole rolling interval on a discrete clock. A start exactly one tick old has left the window. A live distributed dispatch has at most two ticks of activity left. Admission and time advance serialize. Slot return cannot refund a start.
- A local tentative reservation holds the only slot through the provider decision. The journal records the actual outcome even when an acknowledgement is lost. Resolution requires evidence that the caller never entered. An abandoned authorization remains charged. [Delayed local confirmation](../../../openspec/changes/add-shared-execution-resource-limits/artifacts/stage-23-contract.md#execution-boundary) starts a full interval at observation, even if an entire window elapsed while the answer was unknown. This extends exclusion without a second debit. Replaying the same decision cannot enter a body.
- A denial can race a release before the wait is published. Parked requests remain selectable by discovery even if every signal is lost. Dispatch number fixes the order of these three arrivals. An eligible waiter needs no partial allocation. Dispatch 2 cannot be cancelled, so the model must make progress for an unrelated contender.
- Requesting a stop preserves physical ownership. An irreversible fence removes the writer and freezes further renewal. Reclaiming a distributed slot after expiry can leave a body alive. Its late return cannot free a successor. A local body must physically return.
- Weak fairness of time and service assumes eventual store availability, recurring compatible scheduling, resolution of uncertain writes and eventual return or a stop followed by legal reclamation. Each service action advances a finite, acyclic dispatch lifecycle. Activity and replay alone cannot satisfy service fairness. A permanently blocked local body or a provider that never recovers falls outside this liveness claim.

The model checks single-writer authority, conservation, atomic spending and dispatch, fresh entry, frozen horizons, stale returns and eventual drain. It abstracts provider locks and the signal transport. It does not model arbitrary capacities, class priority, per-lane schedules, an unbounded request stream, protected settlement or the safety of external effects. These require independent implementation and workload checks.

## Reproduce

Use PowerShell 7 and Python 3 from the repository root. Pass a fresh output directory outside the checkout. The driver verifies the repository TLC pin, checks both complete state graphs and runs each negative control in a separate copy. A timeout, parse error or counterexample to the wrong property fails verification.

```powershell
$tools = ./scripts/verification/Initialize-TlaTools.ps1
$output = Join-Path ([IO.Path]::GetTempPath()) ("admission-" + [guid]::NewGuid())
python -B verification/tla/ordinary-admission/verify.py --java $tools.Java --jar $tools.Jar --output $output
```

## Evidence

With TLC 1.7.4 and Java 21.0.9+10, local admission explored 858 distinct states to depth 15 and distributed admission explored 1,239 to depth 20. Both finished with empty search queues and passed the temporal checks.

| Deliberate fault | Required detection |
|---|---|
| Commit without recording the rolling start | StepSafety |
| Charge again on replay | Accounting |
| Forget the full window after delayed local confirmation | StepSafety |
| Invoke a withdrawn dispatch from replay | StepSafety |
| Retain a stale writer on release | Authority |
| Free the local slot on a stop fence | Conservation |
| Renew after the irreversible fence | StepSafety |
| Clear a successor's slot on late return | Conservation |
| Never reconsider parked local requests | Progress |

All nine controls produced the required counterexample. No production code is mutated.
