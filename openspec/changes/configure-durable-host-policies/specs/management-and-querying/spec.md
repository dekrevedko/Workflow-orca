## ADDED Requirements

### Requirement: Durable operational sweeps use a host-owned inactivity threshold
The Durable host SHALL use `OperationalSweepInterval` for its periodic operational and scoped reservation maintenance cycle. It SHALL apply `StuckDetectionThreshold` consistently to hosted operational statistics and corresponding diagnostics. Preserve MG-040 detection duties, explicit query thresholds and independent maintenance eligibility checks.

#### Scenario: Two hosts observe the same inactive instance
- **WHEN** two hosts use different thresholds and observe a nonterminal instance whose inactivity lies between them
- **THEN** each hosted observation SHALL reflect its own threshold and identify the threshold in stuck diagnostics
- **AND** the threshold alone SHALL NOT cancel, fence, retry, release, quarantine or advance the instance

#### Scenario: An explicit statistics request supplies a different threshold
- **WHEN** an operator provides a valid threshold in a direct statistics request
- **THEN** the explicit value SHALL govern that request without changing later hosted sweeps
