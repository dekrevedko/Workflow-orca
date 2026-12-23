## ADDED Requirements

### Requirement: Ordinary distributed admission commits with dispatch authorization
The provider SHALL serialize the permit, start charge, exact attempt checkpoint, dispatch authority, control check and removal of the matching wait in one atomic decision. It SHALL bind a unique physical dispatch to a store incarnation, partition, resource and policy revision, instance generation, fiber occurrence, instruction, operation, ordinal and current owner fence. Authority SHALL be reconciled by exact identity after uncertainty. All business entry SHALL follow a confirmed current authorization. No provider transaction SHALL span user code.

#### Scenario: Concurrent last-slot contenders
- **WHEN** two hosts race for the final slot and start allowance
- **THEN** exactly one can commit authorization, and the other durably waits without any debit or entry
- **AND** a transaction aborted between writes leaves neither dispatch nor charge

#### Scenario: Missing keys and unrelated workflow progress
- **WHEN** the first transaction creating a budget pauses after exclusion and other hosts request the same key and a distinct key in the same partition
- **THEN** only contenders for the same budget serialize on it. A distinct budget and an unrelated workflow append can commit before the pause ends
- **AND** the provider pins the store, reserves discovered keys in a consistent order before instance authority, then revalidates dependencies and samples authoritative time. A changed dependency can restart only before mutation within the original budget

#### Scenario: A parked timed step has no speculative attempt
- **WHEN** a fresh timed step waits longer than its configured step timeout across several scheduler visits
- **THEN** no attempt-in-flight checkpoint or step deadline is committed until the single granting decision. A due workflow deadline prevents entry. An uncertain prior attempt keeps its original ordinal and absolute deadline

#### Scenario: A budget examines another instance's expiring permit
- **WHEN** reclaiming a grant needs the activity of a different instance while that instance is returning or being stopped
- **THEN** all affected keys and owners follow the same exclusion order in both paths. A changed owner set causes rediscovery before mutation. No path holding instance authority acquires an earlier budget reservation

#### Scenario: Restore and mixed versions
- **WHEN** a store is restored with pending waits, charged starts, live grants and a previous decision whose reply was lost
- **THEN** the supported recovery procedure preserves decision identity, charge history, ordering and the last confirmed horizon, fences stale incarnations and rejects incompatible workers before dispatch
- **AND** no ordinary operation changes protected governance records or converts unresolved obligations

#### Scenario: Lost reply and replacement
- **WHEN** the commit response is lost and the same decision is queried more than once
- **THEN** reconciliation returns its existing identity without a second invocation, grant or debit
- **AND** any permitted new invocation uses a new dispatch ID while preserving the existing operation, ordinal and deadline on uncertain redispatch

#### Scenario: Conflicting control or disconnected worker
- **WHEN** an accepted stop, due deadline, stale owner, changed revision or unavailable store prevents confirmation
- **THEN** no unconfirmed body starts, and an uncertain decision is reconciled before redispatch without falling back to a local grant

### Requirement: Durable ordinary waits retain exact identity and a next action
The provider SHALL atomically record a denied occurrence and its ordered wait, eligibility time or release dependency, independent recovery path and safe disposition of the triggering work before relinquishing the last durable delivery. The record SHALL distinguish loop iterations, parallel branches, item occurrences, generations and attempts. Local Durable waits SHALL retain re-admission intent only. Discovery SHALL be bounded, capability-aware and indexed.

#### Scenario: Crash around parking
- **WHEN** the request races a release or the process exits before or after the wait commit
- **THEN** a surviving delivery or recoverable exact wait remains and a concurrent release cannot strand the request
- **AND** replay creates no duplicate queue entry or restart-surviving local slot

#### Scenario: Cancellation races a grant
- **WHEN** a branch loses, a generation ends or cancellation commits while a wake is outstanding
- **THEN** a winning cancellation removes the corresponding pending request before fiber retirement, invalidates the wake and reconsiders the next eligible waiter
- **AND** a prior winning grant follows active-body fencing and return rules without a second release

#### Scenario: Recover after all hosts stop
- **WHEN** every host stops with pending local and distributed requests and a compatible host later starts
- **THEN** that host discovers due work, rechecks current local capacity and preserves distributed queue order and spent starts
- **AND** inconsistent indexes are reconciled against authoritative occurrences without resurrecting terminal work
