# Protected execution across a change of owner

This companion to [LeaseDispatch](../README.md) starts with the same activated two-pool grant. It derives the retry election from actual return and attestation events. Its separate profile directory preserves the historical R05 input set. It covers [task 2.2](../../../../openspec/changes/define-protected-execution-lifecycle/tasks.md) and the [bounded verification plan](../../../../openspec/changes/define-protected-execution-lifecycle/artifacts/verification.md#evidence-by-method).

Run from the repository root with PowerShell 7 and the repository's [pinned tools](../../toolchain.json).

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/lease-dispatch/protected-lifecycle -ModuleName ProtectedLifecycle -CheckLivenessAtEnd
```

## Bounds and observations

One occurrence retains token A across two workers, one possible loss of A's grant, at most two policy ordinals and at most three physical authorizations. Worker and ordinal together distinguish dispatches in this bound. Deadlines 30 and 60 stand for immutable coordinates. Timer eligibility is a separate transition. Six initial histories exercise a first predicate failure, ordinary success, attested rollback, bare failure without an external job, a failure with an escaped job and timeout.

| Contract | Modeled decision |
|---|---|
| CR-081 and DR-082 | A fenced Ready or Retry position proves non-entry for the next dispatch. After authorization A may enter late. B waits for exact return or proven death and retains ambiguity on same-ordinal replay. Timeout can elect a new ordinal before return. |
| AC-671 and AC-672 | Rollback, bare failure and escaped submission return the same error. Only the trusted boundary records the dispatch that rolled back. Election stores that binding and uncertainty together. A successful retry leaves earlier uncertainty intact. The predicate trace contains no dispatch. |
| DU-084 and PR-082 | The workflow writes private intent, governance releases the full original group and promotes the waiter, then the workflow consumes the exact receipt. Loss can intervene after each commit. Recovery requires the persisted wake. |
| MG-083 and AC-673 | Committed detachment permits publication while retaining both tickets. A trusted stop call requires all possible bodies and jobs gone. Confirmation may precede or follow publication. The workflow subsequently consumes the confirmed receipt. |

The independent safety checks use authorization history, external jobs, actual ticket sets and receipts. `Safety` assumes no fairness. `Progress` assumes weak fairness for recovery, physical completion or proven death, timer eligibility, enabled owner work, eligible proof and confirmation. It checks publication and drain after an ordinary decision or proof, even when a remote job never ends. `Drain` additionally assumes eventual job termination. These finite actions assume responsive storage and an eligible replacement.

## Counterexamples and witnesses

The [manifest](profiles.json) names each expected result. The three normal searches must finish with an empty queue. At these bounds each visits 1,875 distinct states at depth 22.

- Nine mutations require the named invariant failure and a TLC trace (exit 12). They introduce worker-local certainty, early publication, a dropped wake, a partial release, return treated as stop, overlap, proof substitution on the same ordinal, trust in a bare error and inferred non-entry after authorization.
- Two temporal controls require exit 13 for their sole property. `StrandedIntent` drops the wake and lets recovery stutter after loss. `NoExternalStop` removes job fairness and leaves a published quarantine reserved.
- Six unfaulted witnesses require exit 12 on inverted predicates. They reach delayed clean handoff, a live job at publication, a job surviving process death, loss on either side of authorization and recovery after promotion without a second release.

This finite abstraction assumes trustworthy attestations, serialized conditional writes and one eligible successor. It does not certify actual provider locking, wall-clock deadlines, multiple simultaneous duties, sibling or DAG scheduling, or the implementation. Those checks remain in the native verification plan.
