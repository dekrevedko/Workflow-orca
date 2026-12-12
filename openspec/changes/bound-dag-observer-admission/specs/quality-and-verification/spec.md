## MODIFIED Requirements

### Requirement: Completion waits are notification-driven and race-free
Verification SHALL prove `WorkflowInstanceHandle<TOutput>.WaitForOutputAsync`, the `WorkflowStartResult<WorkflowInstanceHandle<TOutput>>` helper of the same name, and `DagRunHandle.WaitForTerminalAsync` observe completion without missing a registration race.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Workflow output subscribes before its first authoritative output read. A pending DAG wait attaches to a shared observation at the observed version or subscribes and rechecks. An initial terminal or integrity-fault result requires no subscription. Tests SHALL prove typed saturation after a denied initial registration or renewal and authoritatively recheck terminal and integrity-fault precedence. Ephemeral output and DAG terminal waits SHALL be verified without periodic reads. Durable workflow output verification SHALL prove the one-second refresh bound under a controlled clock after a pending read completes, including remote terminal state and suppressed hints. Terminal state committed before, during, or after notification registration SHALL be observed without a missed wakeup. Caller cancellation SHALL cancel only the local wait and SHALL NOT mutate workflow, DAG-run, or child cancellation state.

#### Scenario: Terminal commit races output and DAG wait registration
- **WHEN** terminal output or a terminal DAG snapshot commits at every register/recheck interleaving
- **THEN** each wait completes once from authoritative committed state; if the initial read sees the result or a local hint is delivered, no polling-clock advance is required

#### Scenario: Caller cancels a completion wait
- **WHEN** a caller token wins while the workflow or DAG remains nonterminal
- **THEN** the waiting call cancels locally and no runtime cancellation command or state transition is emitted

#### Scenario: Durable refresh cost and ownership
- **WHEN** independent runtime instances share a durable store, multiple callers wait, hints repeat, or a slow pending read spans timer intervals
- **THEN** controlled-clock verification counts the reads, verifies the one-second no-hint cadence per pending caller, coalesces queued signals and observes at most one outstanding read per waiter

#### Scenario: Durable waiter cleanup
- **WHEN** a wait observes remote success, terminal-without-output, deletion, cancellation, shutdown, owner disposal or a provider exception
- **THEN** verification checks the corresponding result or error and proves the waiter releases its timer and subscription without changing workflow state

## ADDED Requirements

### Requirement: DAG observer bounds have executable qualification

Verification SHALL exercise atomic final-slot admission across two independent stores, live
renewal at the limit, expiry and new admission, isolation between runs, and the existing cursor,
claim and append races on each retained provider.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Hosted tests SHALL prove that simultaneous
waiters at one host and version share a subscription, that individual cancellation preserves
other waiters, and that last-caller cleanup cannot remove a new observation. A controlled clock
SHALL force a shared lease expiry, replacement admission and denied renewal with both caller roles
attached. Verification SHALL
force internal child progress during capacity exhaustion and preserve public notification-only
waiting. Cleanup tests SHALL quantify expired work and prove progress past poison and active claims.

#### Scenario: Candidate measurement reaches the configured limit
- **WHEN** candidate append and terminal recheck cost are measured at 64 subscriptions and at an observer-free control
- **THEN** independent cohorts report latency, subscription work, notification backlog and relevant expiry state separately for each provider
