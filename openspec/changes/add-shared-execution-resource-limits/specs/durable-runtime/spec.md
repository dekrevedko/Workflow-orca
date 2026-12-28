## ADDED Requirements

### Requirement: Ordinary distributed permits follow exact physical activity
The engine SHALL reuse the authoritative activity deadline of the admitted physical dispatch without a separate periodic permit writer. A cached deadline SHALL trigger a serialized recheck. Only confirmed physical return or authoritative expiry of that exact ordinary grant SHALL permit reclamation. Late decisions SHALL be fenced. Neither time nor ordinary release SHALL settle a protected lease or attest an external effect.

#### Scenario: Healthy long operation
- **WHEN** a cached deadline passes but the matching dispatch has renewed its activity
- **THEN** a contender retains the existing grant and refreshes the next check without exceeding the configured valid count
- **AND** host liveness and unrelated workflow renewals cannot extend this grant

#### Scenario: Hung body and committed fence
- **WHEN** the workflow commits an irreversible stop or timeout fence for this body
- **THEN** the engine requests cancellation, rejects late publication and freezes ordinary capacity renewal at the last confirmed activity deadline, allowing earlier release on physical return
- **AND** continued physical observation for other safety duties cannot extend the frozen horizon

#### Scenario: Stop request precedes the irreversible fence
- **WHEN** a cancellation request is accepted while a physical invocation remains live
- **THEN** the request alone neither releases capacity nor proves a terminal result. The first committed irreversible fence for that dispatch records the horizon from the winning activity observation once. Subsequent fences and late activity cannot move it
- **AND** a host-local body continues to occupy its slot until physical return

#### Scenario: Partition and late return
- **WHEN** activity expires and a replacement takes capacity while the former worker continues running
- **THEN** the old grant cannot renew, release replacement capacity or commit a stale result
- **AND** suspected overlap is observable even though valid grants stay bounded

#### Scenario: Evidence is unreadable
- **WHEN** an authority record is absent, corrupt or belongs to another incarnation
- **THEN** the affected resource fails closed with diagnostics and a recoverable check instead of inferring an expiry or settling protected work

### Requirement: Ordinary saturation suspends visits and promptly wakes eligible work
The engine SHALL park the exact occurrence before author entry, release its mutation turn, execution-path token and continuation visit, and keep eligible siblings and unrelated work serviceable. The parked request SHALL consume no new attempt time, start, business retry or worker failure budget. Previously committed absolute deadlines, workflow controls, ForEach membership and DAG admission SHALL retain their own semantics.

#### Scenario: Unrelated work under saturation
- **WHEN** eight visits contend for two slow slots and an unrelated ninth workflow arrives
- **THEN** six denied requests can relinquish their workers and the ninth can start before either active body returns
- **AND** waiting beyond the owner renewal window does not cancel the start or require a live owner to keep the wait alive

#### Scenario: Release or timed eligibility
- **WHEN** a return, expiry, cancellation, rate boundary or policy review makes a request eligible
- **THEN** durable state identifies bounded due work and a local post-commit coalesced signal prompts the scheduler to check it at the next service opportunity
- **AND** duplicate, delayed or absent hints cannot grant work, erase a deadline or disable independent periodic recovery by another compatible host

#### Scenario: Rate-only wait and lost wake
- **WHEN** all bodies have returned and only the rolling window prevents a start
- **THEN** a live scheduler arms the earliest due time without requiring a release. If the registering host dies and every local signal is lost, bounded periodic discovery by a compatible host recovers the exact waiter
- **AND** duplicate discoveries neither authorize work nor debit the budget

#### Scenario: Siblings, retry and shutdown
- **WHEN** one occurrence waits for a resource and another sibling becomes runnable or a host drains
- **THEN** the sibling can advance under existing path limits, a fresh attempt deadline begins only at admission, and shutdown leaves recovery possible
- **AND** neither a blocked ForEach member nor a started DAG child loses its independent admission merely because the step is parked
