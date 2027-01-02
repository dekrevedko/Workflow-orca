## Purpose

Define the behavior of the primary state-driven OrcaCore runtime, including ephemeral execution
where ordinary `Wait` residency is runtime and hosting policy rather than a separate authored node.
## Requirements

### Requirement: One logical mutator advances each instance at a time
The state-driven runtime SHALL serialize execution per workflow instance so only one logical mutator can advance an instance state transition at a time. Both modes SHALL route every advancement trigger through one non-reentrant execution owner for that instance. A cold or idle instance MAY have no owner. Only the current owner SHALL select a fiber, authorize author code, accept a result or advance the position. Temporal thread affinity is unnecessary.

#### Scenario: Concurrent work targets the same instance
- **WHEN** two operations attempt to advance the same workflow instance concurrently
- **THEN** the runtime commits their effects in a valid serialized order without overlapping mutation

#### Scenario: A continuation races a compatible start and a slow step
- **WHEN** a foreground start owns a step and the same key and a background continuation arrive before its result commits
- **THEN** reuse SHALL preserve the instance identity and a busy observation SHALL neither re-enter the step nor write a continuation failure, change its version, consume retry or poison budget, or invalidate its result
- **AND** a one-attempt business failure SHALL remain the failed result even when the pump wakes repeatedly

#### Scenario: A blocked key has a neighbor
- **WHEN** one instance blocks in user code and another instance in the same registry starts, replays a key or receives a due timer
- **THEN** registry and timer dispatch SHALL release shared scheduling resources before waiting for user work and allow unrelated ready instances to advance subject to configured capacity

### Requirement: Interpreter executes control flow deterministically
The runtime SHALL interpret each selected fiber through one linear instruction position.

#### Scenario: Contract checks across all cases
- **WHEN** checking state transitions against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

It SHALL
represent supported nested `If` through explicit conditional continuations and supported root
`Parallel`/`ForEach` through explicit single-entry/single-exit scopes. Equivalent fixed child
inputs and results SHALL produce the same post-join state regardless of child completion
interleaving because merge order is derived from stable authored branch or item order rather than
scheduler timing. This requirement does not authorize fan-out inside a child body.

#### Scenario: Equivalent branch results complete in different orders
- **WHEN** the same logical branch outcomes arrive with different interleavings
- **THEN** the runtime supplies them to merge in canonical authored order and produces the same post-join state and continuation

#### Scenario: Supported nested conditional is interpreted
- **WHEN** a root, branch, item, loop, conditional, or leased body reaches a nested `If`
- **THEN** the interpreter follows its explicit conditional continuation and rejoins the same linear fiber without creating a nested fan-out scope

#### Scenario: Child body reaches another linear instruction
- **WHEN** a root-fan-out child completes a supported nested conditional, wait, delay, resource scope, or business step
- **THEN** the same child fiber advances to its next linear instruction under the shared interpreter rather than invoking a shape-specific child runtime

### Requirement: Lifecycle transitions are explicit and terminal states are final
The runtime SHALL model workflow lifecycle transitions explicitly and SHALL reject further advancement once an instance reaches a terminal outcome such as completed, failed, or terminated.

#### Scenario: Event arrives for a completed instance
- **WHEN** a completed workflow later receives a resume or event-delivery attempt
- **THEN** the runtime rejects or ignores the request according to explicit terminal-state policy instead of resuming work

### Requirement: Ephemeral mode has explicit limitations
When the runtime is used without durable persistence, it SHALL support short-lived orchestration and in-memory waits while providing no restart-safe rehydration. Wait residency SHALL remain a runtime and hosting policy rather than an authored node distinction, so ephemeral `Wait` SHALL NOT survive process loss and SHALL NOT be distinguished by a separate authored member. The ephemeral builder SHALL NOT expose durable-only capabilities such as root `ContinueAsNew` or scoped `AcquireResources`.

#### Scenario: Host restarts in ephemeral mode
- **WHEN** an in-memory workflow instance is waiting and the process restarts
- **THEN** the prior instance state is not recoverable and no cold wait residency is claimed

#### Scenario: Ephemeral author looks for durable-only capabilities
- **WHEN** an ephemeral author looks for root `ContinueAsNew` or scoped `AcquireResources`
- **THEN** the members are absent from the statically selected ephemeral builder

### Requirement: Optional resource governance composes with instance serialization
When host-level concurrency or named resource pools are enabled (see `runtime-resource-governance`), those limits SHALL apply to operational capacity and shared external resources without replacing the requirement that at most one logical mutator advances a given instance at a time.

#### Scenario: Pool limit and instance lock coexist
- **WHEN** two instances both hold slots from the same named pool
- **THEN** each instance still advances under serialized-per-instance semantics so state transitions for one instance do not interleave with another mutator for that same instance

### Requirement: Failure handling is part of the runtime contract
The runtime SHALL capture workflow failures as explicit state transitions with inspectable error details instead of leaving step exceptions as unstructured host failures.

#### Scenario: Step throws or returns failure
- **WHEN** a workflow step fails during execution
- **THEN** the instance transitions into a failed state with runtime-visible failure information

### Requirement: Instance status derives from aggregate fiber runnability
The runtime SHALL derive instance residency status from all nonterminal fibers. An instance SHALL remain `Running` while at least one fiber is runnable and SHALL be `Waiting` only when every nonterminal fiber is blocked on a committed obligation.

#### Scenario: One branch waits while a sibling is runnable
- **WHEN** one child fiber registers a wait and another child fiber remains runnable
- **THEN** the waiting fiber is blocked but the workflow instance remains `Running`

#### Scenario: Every active fiber is blocked
- **WHEN** all nonterminal fibers are blocked on waits, timers, children, jobs, resources, or scope joins
- **THEN** the workflow instance transitions to `Waiting`

### Requirement: Runtime modes share execution semantics
Ephemeral and durable execution SHALL consume the same compiled-plan model and SHALL implement the same fiber, scope, join, merge, cancellation, and terminal semantics for capabilities supported by both modes.

#### Scenario: Contract checks across all cases
- **WHEN** checking state transitions against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Persistence residency and durable-only compatibility handling SHALL be the only mode-specific differences for those shared behaviors. A local capability miss SHALL defer durable execution to a compatible worker. Only proven durable incompatibility or exhausted genuine failure qualifies for parking. Subject to that restriction, Durable mode MAY enter `Parked` for definition, plan-fingerprint, envelope-version, poison, or unsupported-capability diagnostics; ephemeral mode SHALL instead report a typed definition-start or execution failure and SHALL NOT enter `Parked`.

#### Scenario: Equivalent workflow runs in both modes
- **WHEN** an equivalent supported definition receives the same branch results and external events in ephemeral and durable modes
- **THEN** both modes produce the same observable business outcome, merge ordering, and residual cleanup

#### Scenario: Unsupported or incompatible execution is reported by mode
- **WHEN** a definition is unsupported by the selected mode or persisted durable execution is incompatible with its registered plan
- **THEN** ephemeral execution reports a typed failure while durable execution records the applicable `Parked` reason and diagnostics

### Requirement: Quantum rotation is runtime-owned
The runtime SHALL commit a selected fiber's current progress at its scheduler-owned quantum
boundary and SHALL allow another runnable sibling to advance before selecting the same fiber
again when the fairness bound requires rotation. No authored `Yield`, `StepResult.Yield`, engine
result bridge, alias, or tombstone SHALL expose this scheduling decision.

#### Scenario: First branch exhausts repeated runtime quanta
- **WHEN** the first runnable branch repeatedly reaches the internal quantum bound while another branch remains runnable
- **THEN** the scheduler advances the sibling within the configured fairness bound without an author-returned yield result

### Requirement: Owner turns and physical invocations have separate lifetimes
The owner SHALL run bounded turns, admit at most one unfenced invocation per instance and retain exclusive advancement authority through the winning decision. While a body is active the owner SHALL handle control, timing, settlement and pending-work bookkeeping without arbitrary business reentry. It SHALL NOT wait on blocked user code to elect a timeout or signal cancellation.

#### Scenario: Isolation of a physical invocation
- **WHEN** the owner dispatches a body
- **THEN** every body SHALL use detached state
- **AND** every result SHALL bind the exact activation, occurrence and physical dispatch
- **AND** a superseded result SHALL NOT advance workflow state
- **AND** an actual return SHALL free only the returning body's physical obligations.

#### Scenario: A synchronous prefix holds a single slot
- **WHEN** a timed body blocks before yielding and ignores cancellation while holding the only throttle or transient pool slot
- **THEN** the owner SHALL decide timeout, signal the token and discard late mutations without reacquiring that slot
- **AND** the slot SHALL remain occupied until the body returns even if output observation already completed

#### Scenario: Cooperative fan-out
- **WHEN** one ForEach item suspends while a sibling is runnable
- **THEN** the item SHALL release its path token, retain its admitted item slot and let the owner select the sibling under the existing quantum and join rules
- **AND** each DAG child SHALL have an independent instance owner without consuming its parent's run turn during execution

#### Scenario: A retry becomes eligible
- **WHEN** a fixed delay elapses before a new attempt has capacity
- **THEN** eligibility alone SHALL NOT consume a fresh execution deadline or authorize a dispatch
- **AND** the owner SHALL check the absolute workflow deadline and admit the new attempt with its own deadline immediately before dispatch

### Requirement: Instance wake handoff preserves work and settlement
Both modes SHALL coordinate enqueue, idle detection, eviction and successor activation atomically per instance. Only equivalent wake hints MAY coalesce. Accepted work, controls and returns SHALL survive ordinary mailbox saturation within the mode's lifetime. Ephemeral ownership SHALL remain process-local and preserve provisional-start, admission, retirement, host stop and physical settlement rules. A caller observing output SHALL NOT take execution authority.

#### Scenario: An early timer fires during handoff
- **WHEN** a one-shot callback arrives early or during dispatch retirement and the successor claims the same instance
- **THEN** the runtime SHALL recheck time, restore the exact pending wake when early and process the due obligation once
- **AND** both dispatches SHALL remain counted through their final handoffs even if the predecessor leaves the per-instance dispatch set

#### Scenario: An idle transition races an enqueue
- **WHEN** a producer observes a retiring lane, or the ordinary mailbox is full as a control and a physical return arrive
- **THEN** the work SHALL reach the incumbent or a single successor through reserved delivery or retained work without loss, a second interpreter or a callback reviving an expired occurrence

#### Scenario: The ephemeral host stops
- **WHEN** a provisional start aborts or a fenced body still owns callbacks, commits or capacity during shutdown
- **THEN** an unaccepted start SHALL publish no handle or receipt and settlement, retirement and completed shutdown SHALL wait for the applicable physical obligations
- **AND** an incomplete stop SHALL retain dependency ownership without implying that a replacement host can recover the instance

#### Scenario: The workflow deadline arrives during ephemeral shutdown
- **WHEN** Stopping seals ordinary producers while an accepted output waiter and an uncooperative current attempt remain
- **THEN** the shutdown owner SHALL acquire tracked control-only deadline responsibility before releasing the timer's pin and submit any due election to the instance owner without restarting business work
- **AND** absent an earlier final decision the waiter SHALL observe TimedOut after disposition while StopAsync remains Incomplete until physical obligations and the shutdown task have settled

### Requirement: Local readiness precedes author admission
Both engines SHALL validate the installed definition and exact required readers at admission and recheck after queued work changes owner. Ephemeral SHALL remain local, enforce shutdown admission, and report a typed capability failure before mutating an incompatible instance. Durable SHALL distinguish local absence from a proven invalid durable binding.

#### Scenario: A queued local operation loses its binding
- **WHEN** shutdown, replacement or registration conflict invalidates an operation before author entry
- **THEN** no stale callback executes or publishes and no unrelated local workflow loses its progress

### Requirement: Internal transition checks and application share one decision

For workflow lifecycle commands, protected lease reconciliation and outbox attempt settlement, the owning component SHALL define legal transitions in one deterministic typed policy per lifecycle. A permission query and application with identical validated facts SHALL agree on eligibility and the resulting action. Evaluating it SHALL perform no I/O, state mutation, dispatch, clock sampling or authority acquisition. Only the existing authorized owner or transaction MAY apply the result.

#### Scenario: An earlier permission check becomes stale

- **WHEN** a caller observes an allowed transition and the relevant owner, epoch, version, attempt, control, deadline or supporting evidence changes before application
- **THEN** the applying path SHALL validate current authority and facts at the existing protected boundary and discard any stale decision
- **AND** a positive query SHALL confer no right to mutate, invoke business code or bypass a fence

#### Scenario: A workflow has work on another fiber

- **WHEN** a fiber blocks while a sibling remains runnable
- **THEN** both engines SHALL retain aggregate runnability and SHALL NOT treat permission to register the wait as permission to park the whole instance
- **AND** if all remaining live work blocks, the existing aggregate derivation SHALL determine residency

#### Scenario: A terminal instance receives a late signal

- **WHEN** a workflow reaches a terminal outcome and a late signal, control or outstanding cleanup arrives
- **THEN** the runtime SHALL preserve its existing rejection or idempotent response without reopening business execution
- **AND** independently authorized cleanup MAY complete without changing the terminal outcome

#### Scenario: Release evidence is incomplete

- **WHEN** reconciliation sees a quarantined obligation without sufficient matching proof of release
- **THEN** it SHALL preserve the obligation and SHALL NOT infer release or active lease loss from missing tickets alone
- **AND** a verified provider acceptance SHALL remain distinct from publication by an eligible workflow owner

#### Scenario: A dispatch attempt has been superseded

- **WHEN** an earlier dispatcher tries to settle an outbox record after another attempt has claimed it
- **THEN** the provider SHALL reject the stale attempt without changing the current record, sibling attempts or delivery obligations

#### Scenario: A transition is unspecified

- **WHEN** the state, signal or evidence combination has no legal rule
- **THEN** evaluation SHALL grant no mutation and SHALL supply no usable target state
- **AND** the caller SHALL preserve existing invalid-input, conflict, recovery and diagnostic behavior for that operation
- **AND** The policy SHALL distinguish a permitted change from an idempotent outcome, rejection or required revalidation.

### Requirement: An elected failure can end a waiting workflow

Both engines SHALL permit a workflow whose status is `Waiting` to move directly to `Failed` when a failure that ends the instance has won the election. Existing failure, join, retry, quarantine and lease rules SHALL decide which failures end the instance. The transition SHALL NOT elect a failure, and a check of the transition alone SHALL grant no authority to fail the instance.

#### Scenario: The winning failure ends a waiting instance

- **WHEN** a failure that ends the instance wins the election while the instance is `Waiting`
- **THEN** the instance SHALL reach `Failed` once with the details of that failure
- **AND** it SHALL NOT remain nonterminal with the failure discarded

#### Scenario: Another rule keeps the instance alive

- **WHEN** an existing rule keeps a fault for a join, makes it retryable or quarantines it
- **THEN** that rule SHALL apply and this transition SHALL NOT end the instance for that fault

#### Scenario: The workflow deadline is due first

- **WHEN** no final outcome has been elected and the workflow deadline is due at or before the serialized decision on a failure
- **THEN** the instance SHALL reach `TimedOut` and SHALL NOT reach `Failed`

#### Scenario: Cancellation or termination wins first

- **WHEN** cancellation has been accepted or termination elected before the failure
- **THEN** the failure SHALL NOT be applied, even if an engine still stores `Waiting`
- **AND** `CancellationRequested` SHALL have no transition to `Failed`

#### Scenario: The failure was elected first

- **WHEN** a failure that ends the instance has been elected and a deadline, cancellation or termination arrives while its cleanup is pending
- **THEN** the failure SHALL stand and the instance SHALL reach `Failed`

#### Scenario: The workflow has already ended

- **WHEN** a failure arrives after the instance has reached any terminal status
- **THEN** the status, failure details and terminal time SHALL stay unchanged

#### Scenario: A durable workflow is parked

- **WHEN** a parked workflow is shown as `Waiting`
- **THEN** this transition SHALL NOT resume it or make it fail while it remains parked

#### Scenario: A durable failure is published from a blocked position

- **WHEN** a durable failure that has won the election is published while the instance is `Waiting`
- **THEN** the instance SHALL reach `Failed` in one commit
- **AND** existing lease release, lease loss and quarantine requirements SHALL still apply

#### Scenario: A failed step ends equivalent workflows

- **WHEN** the same step failure, after its policy is exhausted, ends equivalent workflows in both engines under the same order of events
- **THEN** both SHALL reach `Failed` with the same authored location and occurrence
- **AND** this transition SHALL NOT change the code, message or other details that each engine already reports for that failure
- **AND** durable records SHALL still omit exception types and live exceptions
