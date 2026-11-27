# Ephemeral attempt deadline election

One runtime observation competes with an optional timer. The first decisive visit
to `StepAttemptDecision.Elect` fixes Result or Deadline. The timeout hook and
decision notification occur after the election lock, and physical wrapper completion
can be later still. This model checks that those cuts cannot change the cause or
authorize a late marker. [Reviewed E01 design](../ephemeral-coverage/E01-attempt-election-test-design.md)

## Scope and checks

The initial state chooses success, returned business failure, thrown business error,
pre-observation wrapper fault, or wrapper cancellation. Business and pre-observation
wrapper paths are exclusive. There is one occurrence/attempt, three ordered clock
regions (before/equal/after the deadline), zero/one early and zero/one due timer
invocation, one physical completion and one consumer outcome. Early rearm requires
an actual remaining duration; finding an existing result winner does not rearm.
Clock movement backwards is covered by a C# schedule and excluded from this model.

The [contract](AttemptElectionContract.tla) derives eligibility from raw gate visits,
independently of the implementation election branch. A timer before the deadline
is nondecisive; the first business/wrapper observation before it requires Result;
the first decisive visit at/after it requires Deadline. Properties check both
directions, retained winner, selected cause, authorized marker and downstream work,
single timeout dispatch and post-hook notification. The [protocol](EphemeralAttemptElection.tla)
keeps actual winner, local decision, hook, notification and physical completion separate.

The normal search completes 3,514 distinct states / 7,530 generated, empty queue.
Ten reachability witnesses require the named ordering, including fault/cancel/body
completion during an entered timer hook, a body electing its own timeout, late
throw after a timer-first election, and a due timer before timely-result physical
completion. Six seeded faults each violate their specified property. See the
[crosswalk](crosswalk.md) and [E01 evidence record](../ephemeral-coverage/E01-implementation-evidence.md).

This is safety-only; no fairness, guaranteed timer arrival, user/callback return,
workflow completion, retry, capacity conservation, host shutdown or external-effect
guarantee is claimed. A quiet self-loop is permitted only when the independently
defined internal-work obligation is absent and no internal action is enabled.
Unexpected internal wedges remain failures. TLC deadlock checking stays enabled.

## Source correspondence and reproduction

The C# suite executes root, branch and item authoring paths with a suppressed timer
so observation alone determines the result. The matrix covers before/equal/after ×
success/returned failure/thrown failure × synchronous/asynchronous observation.
Child results actually contribute marker 99 to parent output in positive controls.
Friend-level tests exercise the real helper's hook gap and wrapper fallback;
WorkCompletionPending tests hold the real lifetime wrapper, and a manual clock
tests backwards UTC rearming against the original absolute deadline.

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/ephemeral-attempt-election -ModuleName EphemeralAttemptElection
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release --filter 'FullyQualifiedName~StepDeadlineElectionTests|FullyQualifiedName~SettlementReceiptTests.LogicalTimeout'
```

The existing runner supplies checksum-pinned private Java and TLC. Each profile
retains exact module/config inputs, logs and classification; source provenance
includes owning requirement files. Dedicated CI wiring remains E08. This manually
reviewed abstraction is supported by compiled tests, not a mechanized C# refinement.
