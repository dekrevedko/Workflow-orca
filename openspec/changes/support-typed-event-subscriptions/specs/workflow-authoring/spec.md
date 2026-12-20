## ADDED Requirements

### Requirement: Shared typed interest precedes consumption
Both engines SHALL expose the root declaration and sequential subscription waits of document 17. Declarations SHALL resolve once from detached initialization state, at successful Init publication before subsequent authored work. Each family SHALL have an immutable closed set of concrete typed readers, checked at compile time and bound to the manifest. Existing descriptor calls and dynamic waits SHALL keep exclusive meaning.

#### Scenario: Validating declarations before start
- **WHEN** a host validates a workflow definition
- **THEN** unregistered, ambiguous, duplicate, empty, misplaced or unconsumed declarations SHALL fail before any start.

#### Scenario: A family gains a new implementation
- **WHEN** a new deployment adds a concrete subtype or event version
- **THEN** prior subscriptions cannot see it unless explicitly included in a new definition version

#### Scenario: A loop waits on a shared declaration
- **WHEN** the loop reaches its second wait after one event was consumed
- **THEN** the same resolved interest remains, a new wait identity is allocated and only another pending event may satisfy it
