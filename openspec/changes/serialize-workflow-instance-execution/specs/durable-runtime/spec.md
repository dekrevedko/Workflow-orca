## MODIFIED Requirements

### Requirement: Serialized execution survives eviction and reactivation
The durable runtime SHALL preserve a single logical mutator across eviction and reactivation. Each interpreter entry SHALL acquire or reuse the sole live provider-fenced grant for that store and instance. A stream version alone SHALL NOT authorize entry. Inline drive, cold lookup, matching, timer firing, DAG child activation, redrive and continuation workers SHALL share that owner. A worker SHALL validate the exact definition and plan before admitting business work.

#### Scenario: Evicted instance is resumed under load
- **WHEN** an idle durable instance is evicted and then receives new work concurrently
- **THEN** reactivation still results in a single valid serialized mutation stream for that instance

#### Scenario: Two hosts find the same runnable position
- **WHEN** A owns a live attempted step and B obtains a duplicate continuation for that position
- **THEN** B SHALL NOT enter a second body, mutate the failure budget or acknowledge the last recovery path merely because A is active
- **AND** unrelated instances SHALL remain eligible for distribution

#### Scenario: A callback or older worker encounters the workflow
- **WHEN** a definition-less host accepts an event or a worker lacks the required definition at first runtime lookup
- **THEN** acceptance SHALL retain the inbox and recoverable handoff for an eligible host without executing or parking the workflow as poison
- **AND** staged definitions SHALL be installed and provider binding checked before the first eligible DAG child admission or cold execution

## ADDED Requirements

### Requirement: Deadline election binds the current owner and dispatch
`CompleteWithin` SHALL persist one positive finite absolute deadline measured from instance start and include admission queueing, retries, delays, event waits, lease queueing, and every continue-as-new generation.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

When the workflow deadline wins, the owner SHALL fence admission, cancel runtime waits and timers, signal active attempts, suppress merges and commit the exact cleanup or quarantine disposition. One terminal commit SHALL publish `TimedOut` with `WorkflowDeadlineExceededException` after that disposition. A pending disposition SHALL survive restart and retain the winning outcome. A due deadline SHALL win before a late success even if the wake is delayed.

`WithStepTimeout` SHALL persist and fence one business-step attempt deadline. Only a committed eligible failure or timeout with budget remaining SHALL advance the ordinal. Backoff persists the next ordinal and eligibility. A fresh deadline SHALL be created at dispatch admission after capacity is available. Before first dispatch the runtime SHALL commit the `StepOperationId`, positive retry-policy `AttemptNumber`, optional absolute attempt deadline, unique physical dispatch identity and in-flight marker. Every physical dispatch SHALL mutate a fixed-codec-detached copy of the last committed state. Only a winning successful transition commits it. Failed, timed-out and late copies SHALL be discarded.

Host loss, replay, expected-version conflict and lost responses SHALL preserve the operation ID, ordinal and existing deadline. If an outcome is uncertain, the owner SHALL reconcile the journal first. Permitted redispatch SHALL use a fresh physical identity without consuming policy retry budget. `maxAttempts = 1` permits redispatch of ordinal one but no policy retry. In the absence of an elected final decision, a due workflow deadline or an accepted stop, recovery of an expired in-flight ordinal SHALL commit timeout without redispatch and schedule an eligible retry or exhaust the budget. Outside a durable lease scope, a token-ignoring timed-out body MAY overlap a retry while retaining its physical throttle or transient capacity.

Within a durable lease, successor attempts SHALL wait for actual local predecessor return. Remote recovery SHALL require trusted proof of the prior invocation's return, process death or an end-to-end fence preventing stale protected action. A lost lock or expired grant SHALL NOT count as proof. Preserve `AmbiguousHeld`, exact protection token, tickets, generations and reserved units while the scope remains recoverable. Runtime orchestration SHALL NOT delegate these semantics to Polly.

#### Scenario: Host restarts during a step attempt
- **WHEN** a timed step is in flight across host loss
- **THEN** recovery reuses the persisted operation ID, attempt ordinal, and deadline, fences a late prior result, and consumes no policy retry unless a timeout/failure transition commits

#### Scenario: In-flight deadline elapsed before recovery
- **WHEN** replay loads an in-flight attempt whose absolute deadline already passed and no higher priority decision applies
- **THEN** it commits timeout without redispatch and either schedules the next ordinal within budget or terminalizes when no policy retry remains

#### Scenario: Workflow deadline passes while waiting
- **WHEN** a durable instance remains parked at an event or resource wait beyond its workflow deadline
- **THEN** the runtime commits the workflow timeout decision without treating external protected work as proven stopped

#### Scenario: Retry eligibility is evaluated
- **WHEN** an authored failure, normalized exception, or `StepAttemptTimeoutException` occurs and attempt budget remains
- **THEN** the runtime retries after the fixed delay, while cancellation, workflow deadline, termination, definition conflict, and runtime invariant failures never retry

#### Scenario: Late body overlaps retry
- **WHEN** a token-ignoring timed-out body remains physically active after a retry starts
- **THEN** outside a durable lease scope it has no commit authority, mutates only its discarded copy, and retains physical throttle/transient capacity until return

#### Scenario: Leased timed-out body is still running
- **WHEN** a timed-out attempt inside an active durable lease scope ignores cancellation and remains physically active in the current process
- **THEN** the obligation becomes `AmbiguousHeld`, retains the same `StepOperationId`, protection token, tickets, and reserved capacity, and the next retry does not start until the prior body returns

#### Scenario: Leased attempt is recovered after host loss
- **WHEN** a host is lost with an in-flight leased attempt and its process death is proven
- **THEN** recovery may redispatch the same ordinal with the same `StepOperationId`, deadline, and protection token because the prior process body is gone, while the obligation remains `AmbiguousHeld` until exact scope disposition

#### Scenario: A grant expires during a network partition
- **WHEN** a new owner observes an uncertain protected dispatch without trusted stop or fencing proof
- **THEN** it SHALL NOT redispatch that protected body or reclaim capacity by time alone
- **AND** it SHALL keep deadline, stop, inspection and reconciliation work eligible without creating a busy retry loop

#### Scenario: A timer survives a rollover
- **WHEN** the only root signal is consumed at ContinueAsNew and no later event arrives
- **THEN** rollover SHALL preserve the instance deadline and its effective wake, retire the old generation's obligations and time out the idle successor without another event

### Requirement: Recovery always has a durable next action
A runnable commit SHALL include a durable successor signal. Suspension SHALL retain the exact subscription, timer or grant obligation. An in-flight attempt or pending disposition SHALL be independently discoverable after loss of its grant, even under a longer outstanding pump claim. A busy observation SHALL defer or coalesce a wake without consuming the last recovery path. A cold wait SHALL release execution authority after the suspension commit.

#### Scenario: Restoring an interrupted dispatch
- **WHEN** an owner considers redispatch
- **THEN** the owner SHALL restore a coherent checkpoint and tail, honor pending controls and deadlines, and reconcile ambiguous commits before admitting any redispatch.

#### Scenario: A suspended owner disappears
- **WHEN** a host crashes after recording an active wait, a due retry, a dispatched attempt or a cleanup intent but before signalling a peer
- **THEN** an eligible replacement SHALL discover that duty without another application submission and SHALL resume the same binding and generation without resetting its deadline

#### Scenario: Result versus bookkeeping
- **WHEN** a body returned a known result and an unrelated append changes the version before the outcome is accepted
- **THEN** the current owner SHALL reconcile the existing decision, revalidate the prepared result against its full coordinate and pending controls and never re-invoke the body solely to resolve that conflict
- **AND** a committed outcome with a lost acknowledgement SHALL be observed once without another business entry

### Requirement: Workflow ownership cannot release protected capacity by itself
A new owner SHALL reconcile any pending exact disposition before returning a branch or item, merging, progressing a parent or publishing a terminal notice. If workflow and governance writes are separate, the runtime SHALL persist a uniquely identified intent, condition the action on current authority and exact queue or ticket identity, and require the matching durable receipt.

#### Scenario: Uncertain protected exit
- **WHEN** a protected scope exits with uncertain disposition or uncertain external submission
- **THEN** an uncertain protected exit SHALL transfer to capacity-reserving quarantine
- **AND** elapsed time, owner expiry, successful retry or body return alone SHALL NOT resolve uncertain external submission.

#### Scenario: Queued withdrawal races grant
- **WHEN** a workflow stops while its multi-pool request is transitioning from queued to granted
- **THEN** it SHALL cancel exact queued demand or reconcile the complete winning ticket group before publishing, releasing only causally definite work and quarantining uncertain work

#### Scenario: Release commits before publication and the owner dies
- **WHEN** a definite failure was recorded, governance committed the release and a new worker takes over before terminal publication
- **THEN** that worker SHALL verify the exact receipt, preserve the original failure and publish once without releasing a successor's tickets or repeating the body

### Requirement: Cold resource reservations check all affected workflows
A release or trusted resize MAY reserve a complete ticket group for a cold waiter without its execution grant. Governance SHALL serialize every affected authority in canonical order, validate the partition revision, full affected FIFO prefix, exact occurrence and pools, checkpoint, control revision, pending intents, disposition and deadline, and persist the reservation and recovery wake atomically.

#### Scenario: Reservation conflict and activation
- **WHEN** a provider attempts a reservation or a worker activates one
- **THEN** changed dependencies SHALL restart the transaction
- **AND** reservation SHALL NOT authorize a body
- **AND** activation SHALL require the waiter's own live execution grant and fresh revalidation.

#### Scenario: Control arrives before cold promotion
- **WHEN** A releases or an operator resizes a pool after B's stop intent but before B's checkpoint changes, or B's deadline has elapsed
- **THEN** governance SHALL withhold B's reservation, preserve FIFO and wake B for disposition without entering a body

#### Scenario: Reservation wins before control
- **WHEN** the reservation commits first, a stop arrives before activation and the host crashes
- **THEN** the replacement SHALL discover and settle the complete group without entry, releasing proven unentered capacity or quarantining uncertainty
