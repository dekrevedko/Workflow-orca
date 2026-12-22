## ADDED Requirements

### Requirement: Durable continuation visits bound workers and additional records separately
One Durable pump SHALL account for worker reservations and additional continuation record reservations across its scheduler, concurrent one-shot callers and recovery. With worker limit W, extra limit E, per-instance limit K and per-read limit B, it SHALL reserve workers before claiming, share W with expired-owner recovery and reserve extra records without waiting. At all times reserved plus occupied capacity SHALL stay within each respective limit.

#### Scenario: The provider receives the tightest bound

- **WHEN** the pump requests a grouped claim
- **THEN** For grouped claims with r reserved workers and e reserved extras, the provider SHALL receive a limit no greater than the minimum of B, the caller's current row limit, r + e and r times K. The pump SHALL verify the response against every requested bound and reject duplicate record IDs even across different attempts before starting a visit.

#### Scenario: Reservation lifetime follows cleanup

- **WHEN** the pump manages admission and outstanding claims
- **THEN** The pump SHALL return unused capacity promptly, hold assigned capacity through attempt cleanup and account for each returned record. The limits apply to local admission, excluding residual database leases after uncertain outcomes or process loss. No extra reservation SHALL authorize a worker, dispatch, longer visit or additional business retry.

#### Scenario: A free worker can take several signals for one instance
- **WHEN** one worker and two extra permits are available, K is three, the read allows three and the selected instance has five eligible signals
- **THEN** the pump SHALL admit up to three signals together using one worker and at most two extra permits
- **AND** the other signals SHALL remain recoverable without another local admission for that active key

#### Scenario: Spare capacity is exhausted while a sibling blocks
- **WHEN** no extra permits remain and a worker becomes available while another visit is blocked
- **THEN** ordinary discovery SHALL remain able to take a first record without waiting for extras, a coalescing timer or completion of the blocked visit
- **AND** due ordinary and recovery sources SHALL retain their existing fair turns even with a single worker

#### Scenario: A small read fills its key allowance
- **WHEN** W is two, B is one, both slots are free and the first visit blocks with another eligible key waiting
- **THEN** the next scheduling opportunity SHALL offer the remaining slot to that peer without waiting for a completion, notification or polling interval

#### Scenario: Claims race with stop or exceed their request
- **WHEN** a claim fails, exceeds a requested bound, or returns after admission has stopped
- **THEN** no invalid or stopped batch SHALL start a visit and all known outstanding attempts SHALL receive conditional cleanup
- **AND** reservations SHALL return exactly once on completion of cleanup, retaining lease recovery on uncertain outcomes

### Requirement: One continuation visit preserves each attempt and its durable outcome
The pump SHALL validate each returned continuation independently, admit at most one active visit per trusted instance in its admission loop and preserve existing single-owner authority across callers and hosts. A group SHALL run one bounded drive from reloaded committed state. The runtime SHALL revalidate authority and capability, controls, deadlines, protected obligations and eligibility, including after takeover.

#### Scenario: A grouped drive has one outcome

- **WHEN** the runtime processes a grouped visit or stops
- **THEN** The runtime SHALL apply DR-034 and DR-036 once per advancement outcome with conditional disposition per included record and attempt. It SHALL NOT synthesize progress, skip terminal cleanup, multiply failure accounting by group size or acknowledge a record based only on sharing an instance. A stop SHALL close admission, preserve the shared drain deadline and leave unresolved work recoverable.

#### Scenario: A bad signal shares an instance with valid work
- **WHEN** an otherwise eligible group contains an unreadable payload, a signal whose payload is not yet due and a valid signal
- **THEN** the pump SHALL poison the malformed attempt, conditionally release the early one and apply only the valid drive outcome to the remaining attempt

#### Scenario: Progress, failure and interruption remain distinguishable
- **WHEN** several validated records share a visit that yields, fails or loses its owner
- **THEN** exhaustion of a runnable segment SHALL permit dispatch acknowledgement only with committed successor evidence, a qualifying failure SHALL count once, and a stale owner SHALL NOT settle a newer attempt
- **AND** cancellation, timeout, control-only takeover, protected cleanup and physical returns SHALL retain their existing service and fencing

#### Scenario: A host stops between conditional settlements
- **WHEN** a host settles one attempt and disappears with others outstanding
- **THEN** the settled attempt SHALL remain settled and a compatible host SHALL be able to reclaim remaining eligible work after expiry, subject to live-key exclusion and fresh execution authority
- **AND** the recovery SHALL preserve operation identity, retry budget, protected-effect evidence and at most one winning outcome
