## ADDED Requirements

### Requirement: Resource predictions guide eligible selection without granting capacity
When enabled in a future release, Durable scheduling SHALL preferentially select likely executable work within a bounded set of eligible candidates. Predictions SHALL be advisory, associated with the current checkpoint or accepted start, and derived without user code. Selection SHALL preserve durable start identity, capability checks, dispatch fences, existing worker and claim budgets, deadlines, backoff, graph dependencies and authoritative resource admission.

#### Scenario: Ninth workflow can run
- **WHEN** earlier eligible keys need a saturated database and an unrelated ready key is visible in the selection window
- **THEN** the scheduler can give the free worker to that key without first loading every blocked workflow or reserving a permit

#### Scenario: Start with a known full first resource
- **WHEN** an accepted start's first known step is predicted to lack capacity
- **THEN** the caller retains its normal accepted handle and idempotency binding, and a bounded durable opportunity for a first visit remains

#### Scenario: Prediction races admission
- **WHEN** another host consumes the last slot or the selected step differs from a stale prediction
- **THEN** the current requirement is checked authoritatively and the baseline park transition handles denial with no double charge

### Requirement: Bounded scheduling deferral preserves progress and control
The scheduler SHALL enforce a finite deferral budget, fair rotation and fallback to ordinary selection for stale, absent or unusable estimates. It SHALL retain independent control, recovery and cleanup service. No missed notification, hot class or permanently inaccurate hint SHALL indefinitely suppress an otherwise eligible key under continued service opportunities.

#### Scenario: Unknown work and runnable siblings
- **WHEN** continuous favored arrivals compete with a dynamic branch or a workflow with a blocked and a runnable sibling
- **THEN** the unknown key receives a bounded opportunity and the runnable sibling is not hidden by the blocked one

#### Scenario: Recovery with one worker
- **WHEN** one worker faces sustained ordinary traffic, lost hints, an expired owner and cancellation
- **THEN** recovery, controls and aged keys receive service under existing budgets without hint-based deadline changes

#### Scenario: Disable the optimization
- **WHEN** estimates disappear or an operator disables ranking
- **THEN** baseline selection can rediscover all accepted and parked work without reauthoring, resource mutation or retry reset
