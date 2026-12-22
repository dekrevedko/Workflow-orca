## ADDED Requirements

### Requirement: Local continuation decisions survive changes of execution owner
A Durable instance SHALL run cooperative branches under one live logical owner. Inline advancement, ordinary claims, expired-owner recovery and local handoffs SHALL apply one bounded follow-up policy after a committed segment. It SHALL distinguish an existing dispatch admission from a retry requiring admission.

#### Scenario: Locality preserves the ownership boundary

- **WHEN** an owner considers another local segment
- **THEN** Each additional segment SHALL revalidate the exact persisted coordinates, binding and worker eligibility, live authority, deadlines, controls and protected obligations. No local preference SHALL extend a hard limit, force host affinity, suppress a required recovery path or permit distributed execution of one instance's fibers.

#### Scenario: Recovery reaches a committed admission
- **WHEN** ordinary or recovered work ends a segment with the same valid timed admission and local capacity and budgets permit
- **THEN** each path SHALL offer prompt local dispatch through a fresh validated segment without waiting for a subsequent expiry scan
- **AND** either path SHALL preserve a durable successor if dispatch must yield

#### Scenario: Zero backoff crosses a segment boundary
- **WHEN** a known retryable failure makes another attempt immediately eligible
- **THEN** the owner SHALL commit the next admission before physical entry and preserve operation identity, advance the retry ordinal once and establish its attempt deadline at admission within the workflow deadline
- **AND** it SHALL yield at the bounded visit limit without consuming a business retry for scheduling alone

#### Scenario: A local successor loses authority
- **WHEN** a stop, cancellation, deadline, incompatible binding, ownership loss or ambiguous commit intervenes before a follow-up
- **THEN** the worker SHALL withhold new business entry until the committed position and pending duties permit it
- **AND** a replacement SHALL reconcile the same committed generation under its own valid authority without accepting a stale result

#### Scenario: A cold wait resumes elsewhere
- **WHEN** an instance suspends and a callback reaches a host without its definition
- **THEN** the suspended owner SHALL release authority and acceptance SHALL retain the durable handoff for a compatible worker
- **AND** resumed branches SHALL remain local to the active owner while independent instances can advance elsewhere

#### Scenario: A driver loop encounters a mandatory yield
- **WHEN** an inline, claimed or recovered visit loops into another segment or reports an exhausted budget with a pending dispatch
- **THEN** each fresh segment SHALL count against the same bounded visit and a mandatory yield SHALL take precedence over the dispatch hint
- **AND** the worker SHALL preserve the durable obligation, relinquish the exhausted turn and require a new fair admission before further business work

### Requirement: Continuation admission reuses free workers fairly
The host SHALL share one bounded continuation worker budget between ordinary claims and expired-owner recovery. It SHALL reserve capacity before assigning work, bound prefetch and outstanding work, and refill available workers without an unrelated batch completion barrier.

#### Scenario: Workers remain available under load

- **WHEN** the host schedules ongoing work
- **THEN** Under continued eligibility, advancing clocks and available storage, repeated local progress and recovery SHALL yield fairly to other waiting keys. Control handling, physical returns and claim cleanup SHALL remain serviceable under load. Existing claim dispositions, admission budgets and failure accounting SHALL apply.

#### Scenario: A long sibling holds one permit
- **WHEN** one body remains active, another continuation becomes due and a worker is available
- **THEN** the host SHALL offer the eligible continuation at the next service opportunity without waiting for the long body to return
- **AND** occupied and reserved permits together SHALL stay within the continuation limit

#### Scenario: Ordinary scheduling and recovery compete for one slot
- **WHEN** a hot key repeatedly yields while ordinary and recovery work for other keys is eligible
- **THEN** the host SHALL give each source progress across successive free visits and SHALL rotate past unavailable or repeatedly failing keys
- **AND** the host SHALL retain distinct claim identities and the last durable recovery path when keys coincide

#### Scenario: Failure or shutdown interrupts refill
- **WHEN** a claim fails, a batch partly completes or shutdown starts with deliveries reserved
- **THEN** the host SHALL observe faults, honor backoff, return unused capacity and conditionally settle or release each delivery it still owns
- **AND** shutdown SHALL stop new admission and drain admitted work under one existing deadline with durable recovery for unresolved work

### Requirement: Local continuation notifications are advisory
Local notifications SHALL be bounded, coalescible, nonblocking and emitted only after a committed runnable obligation. A notification SHALL only request a fresh eligible work scan. Periodic continuation discovery and independent expired-owner recovery SHALL remain sufficient for progress across hosts. Notifications SHALL NOT convey authority, acknowledge delivery, reset backoff, or require a peer connection.

#### Scenario: A timer commits while the pump is idle
- **WHEN** local timer handling commits runnable work and a notification reaches an idle pump with capacity
- **THEN** the pump SHALL request an early normal claim under the same capability filters and authority checks
- **AND** a failed or rolled-back timer operation SHALL publish no success notification

#### Scenario: Signals repeat, arrive late or disappear
- **WHEN** signals are dropped, duplicated, reordered, saturated, or delivered only to an incompatible host
- **THEN** a compatible host SHALL still discover the committed work and SHALL prevent additional business entry caused solely by a stale or duplicate signal
- **AND** a signal flood SHALL neither postpone periodic recovery nor create unbounded pending work

#### Scenario: Host loss leaves entry uncertain
- **WHEN** the host disappears after possible entry and before the result commits
- **THEN** only existing recovery rules MAY permit physical redispatch, under live authority with the same operation, ordinal and absolute deadline, a fresh physical identity and all applicable protected evidence
- **AND** the runtime SHALL accept at most one winning outcome and SHALL reject stale results and dispatch past a winning stop or elapsed deadline
