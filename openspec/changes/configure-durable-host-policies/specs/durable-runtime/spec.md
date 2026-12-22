## ADDED Requirements

### Requirement: Durable hosts schedule discovery and stop from the frozen policy
Durable workers SHALL use `ContinuationPumpInterval` for periodic ordinary discovery and auxiliary sweeps, `ExpiredOwnerScanInterval` for independent expired-owner discovery, `OutboxPumpInterval` for hosted outbox loops, `TimerSweepInterval` for timer sweeps and `OperationalSweepInterval` for operational maintenance.

#### Scenario: Failure pacing preserves scheduling guarantees

- **WHEN** a hosted cycle fails or the scheduler resumes discovery
- **THEN** `TransientFailureBackoff` SHALL pace failed hosted cycles through the shared failure boundary. Preserve producer wakeups, initial discovery, fair source rotation, refill, control and eligibility rules.

#### Scenario: Different clocks compete with continuous wakeups
- **WHEN** ordinary pulses continue and an expired-owner scan becomes due
- **THEN** the scheduler SHALL keep recovery eligible for the next fair opportunity under the shared worker bound even with one worker
- **AND** a configured scan tick SHALL NOT confer execution authority or bypass expiry checks

#### Scenario: A cycle fails while the host is running
- **WHEN** a guarded cycle fails outside stop cancellation
- **THEN** the boundary SHALL use the configured cancellable delay and existing diagnostics without changing persisted retry counts or times

#### Scenario: An entered visit is still running at shutdown
- **WHEN** service or application stopping first signals
- **THEN** stop admission immediately, signal cancellation of remaining entered work at `ContinuationDrainTimeout` and bound conditional cleanup by that same origin plus the drain and four seconds
- **AND** an earlier outer stop budget SHALL NOT be extended and unresolved duties SHALL remain recoverable without inferring workflow cancellation or physical return

### Requirement: Durable segment admission uses the configured worker budget
The worker runtime SHALL apply `MaxCommandsPerSegment` and `MaxSegmentDuration` to entry and resumed drives. Required shared turns and follow-ups SHALL use the component-wise minima of those settings and 32 commands and one second. Each follow-up SHALL additionally admit at most one command. Keep at most three follow-ups, two dispatch opportunities and one immediate retry admission per visit. Preserve independent decision, settlement, path and control limits.

#### Scenario: Inline work reaches the configured limit
- **WHEN** an inline or resumed normal segment has committed the configured command count or reached the elapsed deadline at an admission boundary
- **THEN** admit no further operation in that segment and preserve the established durable path to resume runnable work
- **AND** running code SHALL retain its existing cooperative cancellation and timeout semantics

#### Scenario: A host configures a tighter command bound
- **WHEN** the configured limits are one command and 30 seconds
- **THEN** shared and follow-up work SHALL admit at most one command with a one-second admission deadline and resume eligible work across segments when admission fits the time budget

#### Scenario: The provider check consumes the first admission window
- **WHEN** mandatory checks exhaust the elapsed limit before any command can start
- **THEN** report the no-progress yield, preserve a retryable wake without poison or a tight rescan loop and admit no further work in that segment
- **AND** eligible work SHALL resume when a later visit can admit it within budget

### Requirement: Continuation policy changes preserve durable failure history
On the next attributable failed advance, the handling worker SHALL apply `ContinuationMaxDriveAttemptsBeforePark` to the resulting consecutive count at the unresolved committed position. Below threshold it SHALL persist eligibility after the configured `ContinuationInitialFailureBackoff` doubled for each subsequent failure and capped at 60 seconds. At or above threshold it SHALL follow DR-036 quarantine.

#### Scenario: Failure accounting uses provider time

- **WHEN** a worker applies the continuation failure policy
- **THEN** Use authoritative provider time under exclusion per DR-015 for the recorded failure date, next eligible time and fresh due check before every drive. Preserve classification, reset, conflict and fencing rules. Count a grouped drive once. The policy SHALL NOT govern inbox handoff, business retries or workflow-event delivery.

#### Scenario: A replacement host lowers the threshold
- **WHEN** a position has two recorded failures and a future retry date and another worker uses a threshold of two
- **THEN** honor the stored date and count, with no retroactive quarantine
- **AND** quarantine on the next attributable failure at that position, or clear the streak on successful progress or a conclusive stale or no-op result

#### Scenario: A retained earlier signal reaches a peer with a skewed clock
- **WHEN** a replacement or recovering worker encounters an older signal for a position with a recorded retry date
- **THEN** the serialized eligibility decision SHALL honor provider time and the current committed position regardless of a faster or slower local clock
- **AND** the peer SHALL NOT drive early or let local clock skew indefinitely suppress eligible work

#### Scenario: Several attempts cover one failed visit
- **WHEN** a grouped drive fails at one position below the threshold
- **THEN** persist one failure increment and one due time regardless of group size and preserve the disposition of each attempt
- **AND** large streaks SHALL saturate the delay without arithmetic wraparound

#### Scenario: A publication predates the new host
- **WHEN** a worker starts with different retry settings or a new `WorkflowEventFailureLimit`
- **THEN** honor existing publication limits, inbox handoff evidence and previously quarantined states without reinterpretation
