## ADDED Requirements

### Requirement: Repeatable workload measurements
Performance reports SHALL bind raw samples to the exact build, provider, workload, host, repetition count and expected integrity outcomes.

#### Scenario: A sustained run drains
- **WHEN** planned ingress stops
- **THEN** the report shows resource growth over time, final backlog and ownership, completion counts and any missed limits

#### Scenario: Distinct observers reach capacity
- **WHEN** the workload crosses the current per-run admission bound
- **THEN** the report distinguishes sharing, typed capacity exhaustion, first-usable wake delivery and progress after release

### Requirement: Comparable governance retries
The comparison SHALL keep workload inputs, attempt bounds and correctness checks equivalent for each provider and record unsuccessful calls.

#### Scenario: Delay reduces exhaustion but increases tail latency
- **WHEN** strategies yield conflicting outcomes
- **THEN** the report quantifies both outcomes per provider and leaves the shipped policy unchanged
