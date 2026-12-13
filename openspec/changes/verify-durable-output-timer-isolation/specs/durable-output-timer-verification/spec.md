## ADDED Requirements

### Requirement: Delayed timer callback isolation
The regression suite SHALL exercise a queued callback delivered after its timer is disposed and a later observation round has begun.

#### Scenario: An earlier callback arrives during a new wait
- **WHEN** a matching local hint wins round A and the held callback from A runs after round B arms
- **THEN** B remains pending without an extra authoritative read or timer rearm

#### Scenario: The current wait receives a genuine completion
- **WHEN** the matching workflow commits its output after the delayed callback
- **THEN** the waiter returns that output without advancing the clock and releases its subscription and timer
