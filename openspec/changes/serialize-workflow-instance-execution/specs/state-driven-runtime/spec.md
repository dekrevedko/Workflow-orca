## MODIFIED Requirements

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

## ADDED Requirements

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
