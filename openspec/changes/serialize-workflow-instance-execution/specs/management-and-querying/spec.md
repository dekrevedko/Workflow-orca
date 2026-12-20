## ADDED Requirements

### Requirement: Stop requests bind the active dispatch and owner
`RequestCancellationAsync` SHALL be cooperative and idempotent with `Requested`, `AlreadyRequested`, and `AlreadyTerminal`. `TerminateAsync` SHALL fence progression immediately with `Terminated` or `AlreadyTerminal` and SHALL apply definite cleanup or resource quarantine. Neither operation SHALL reopen an immutable terminal state or treat termination as proof external work stopped.

#### Scenario: Control requests across hosts
- **WHEN** a host requests cancellation or termination
- **THEN** control requests SHALL pass through the same serialization authority as dispatch and result acceptance
- **AND** a durable request from another host SHALL be retained with recoverable delivery and ordered against the owner’s commits
- **AND** an intent alone SHALL NOT satisfy the public reply.

#### Scenario: Single instance is terminated
- **WHEN** a caller invokes terminate on an explicit instance handle
- **THEN** progression is fenced through the owning runtime lane with no redundant confirmation, broad-operation overload, or unsafe lease release

#### Scenario: Live cooperative cancellation crosses hosts
- **WHEN** host B requests cancellation during a step on A, including a protected PostgreSQL step, and a notification is missed
- **THEN** the request SHALL prevent further business admission and success, commit CancellationRequested before returning Requested for active work, and reach the body token through recoverable observation
- **AND** while that step remains known live and no overriding stop wins, the status SHALL remain CancellationRequested, repeat requests SHALL return AlreadyRequested and a rollback SHALL be allowed to settle

#### Scenario: A submission outlives its step
- **WHEN** the step returns after cancellation but its protected submission can still reach an external resource
- **THEN** the owner SHALL transfer the exact unresolved obligation to capacity-reserving quarantine before Cancelled, leave the successor queued and require trusted stop or an effective resource fence before release

#### Scenario: A request races a terminal decision
- **WHEN** a terminal decision wins before a competing request
- **THEN** the requester SHALL observe AlreadyTerminal after publication, with no second decision or changed outcome

Durable dispatch admission SHALL establish a bounded activity window in provider time. Only the original supervising runtime observing that exact live dispatch, observing controls and relaying stop requests SHALL renew the unexpired window, independently of grant renewal. Activity SHALL NOT restore revoked execution authority. Pending observations SHALL have a durable wake and a recheck under serialization. Local ephemeral activity SHALL be known through actual return.

#### Scenario: A worker disappears without a workflow deadline
- **WHEN** the dispatch is revoked, cancellation is pending and the supervisor never reports return
- **THEN** independent proof of process death or an expired activity window SHALL permit logical cancellation once the exact disposition is safe
- **AND** expiry without proof SHALL leave physical stop unknown and uncertain protected work quarantined even if the paused worker resumes

#### Scenario: A reachable worker loses only its execution grant
- **WHEN** takeover fences an active result while the original supervisor keeps reporting live rollback
- **THEN** the new owner SHALL retain CancellationRequested until exact return, confirmed death, subsequent loss of contact or a higher priority decision, without accepting a stale result

### Requirement: Stop and deadline elections follow a single order
Both engines SHALL honor an already elected final decision through cleanup. Otherwise at each serialized decision a due workflow deadline SHALL precede newly presented stop, success or step timeout decisions. Before that deadline, termination SHALL be able to escalate pending cooperative cancellation. A durable owner SHALL persist a winning final decision before deferred cleanup. Only the terminal commit SHALL expose the final status, lifecycle fact and downstream notice.

#### Scenario: Cancellation before terminal publication
- **WHEN** the engine accepts cooperative cancellation
- **THEN** an accepted cancellation SHALL suppress ordinary results, merges, retries and any step timeout not yet elected, including one already due
- **AND** it SHALL retain the workflow deadline and its effective wake until a final election.

#### Scenario: Closing admission and cleanup
- **WHEN** the engine accepts cancellation or elects termination or workflow timeout
- **THEN** the engine SHALL close business admission and resolve owned waits, timers, pending capacity and exact resource obligations before terminal visibility
- **AND** forced termination and workflow timeout SHALL fence active work without joining uncooperative bodies.

#### Scenario: An ignored cancellation precedes a step timeout
- **WHEN** a cancellation is accepted at time 4, the sole step attempt expires at time 5 while still live and no workflow deadline is due
- **THEN** the engines SHALL preserve CancellationRequested without failure or retry, including across durable takeover and on recovery with the unelected timeout overdue

#### Scenario: A step timeout was already decided
- **WHEN** the step timeout was elected first and cancellation arrives
- **THEN** an elected final failure SHALL stand, otherwise the owner SHALL suppress pending retry and track the fenced body separately without treating it as a live rollback

#### Scenario: A deadline overtakes a noncooperative cancellation
- **WHEN** a workflow deadline arrives during pending cooperative cancellation with no final decision
- **THEN** the owner SHALL elect TimedOut, signal the attempt and suppress retry and merge even at exact equality with a step deadline
- **AND** a blocked cleanup SHALL delay terminal visibility without reopening admission

#### Scenario: Force stop and caller cancellation
- **WHEN** an observer cancels its own output wait and an operator later terminates the active instance before its deadline
- **THEN** the observer SHALL affect only its own wait and termination SHALL fence the attempt at the next atomic decision and return Terminated after publication without waiting for the body

#### Scenario: A query times out privately
- **WHEN** a database budget cancels its query while the engine attempt token is active under a configured retry policy
- **THEN** both engines SHALL classify the error as a business failure eligible under that policy without fabricating a workflow cancellation or a pump failure
