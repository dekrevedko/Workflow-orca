## ADDED Requirements

### Requirement: An elected failure can end a waiting workflow

Both engines SHALL permit a workflow whose status is `Waiting` to move directly to `Failed` when a failure that ends the instance has won the election. Existing failure, join, retry, quarantine and lease rules SHALL decide which failures end the instance. The transition SHALL NOT elect a failure, and a check of the transition alone SHALL grant no authority to fail the instance.

#### Scenario: The winning failure ends a waiting instance

- **WHEN** a failure that ends the instance wins the election while the instance is `Waiting`
- **THEN** the instance SHALL reach `Failed` once with the details of that failure
- **AND** it SHALL NOT remain nonterminal with the failure discarded

#### Scenario: Another rule keeps the instance alive

- **WHEN** an existing rule keeps a fault for a join, makes it retryable or quarantines it
- **THEN** that rule SHALL apply and this transition SHALL NOT end the instance for that fault

#### Scenario: The workflow deadline is due first

- **WHEN** no final outcome has been elected and the workflow deadline is due at or before the serialized decision on a failure
- **THEN** the instance SHALL reach `TimedOut` and SHALL NOT reach `Failed`

#### Scenario: Cancellation or termination wins first

- **WHEN** cancellation has been accepted or termination elected before the failure
- **THEN** the failure SHALL NOT be applied, even if an engine still stores `Waiting`
- **AND** `CancellationRequested` SHALL have no transition to `Failed`

#### Scenario: The failure was elected first

- **WHEN** a failure that ends the instance has been elected and a deadline, cancellation or termination arrives while its cleanup is pending
- **THEN** the failure SHALL stand and the instance SHALL reach `Failed`

#### Scenario: The workflow has already ended

- **WHEN** a failure arrives after the instance has reached any terminal status
- **THEN** the status, failure details and terminal time SHALL stay unchanged

#### Scenario: A durable workflow is parked

- **WHEN** a parked workflow is shown as `Waiting`
- **THEN** this transition SHALL NOT resume it or make it fail while it remains parked

#### Scenario: A durable failure is published from a blocked position

- **WHEN** a durable failure that has won the election is published while the instance is `Waiting`
- **THEN** the instance SHALL reach `Failed` in one commit
- **AND** existing lease release, lease loss and quarantine requirements SHALL still apply

#### Scenario: A failed step ends equivalent workflows

- **WHEN** the same step failure, after its policy is exhausted, ends equivalent workflows in both engines under the same order of events
- **THEN** both SHALL reach `Failed` with the same authored location and occurrence
- **AND** this transition SHALL NOT change the code, message or other details that each engine already reports for that failure
- **AND** durable records SHALL still omit exception types and live exceptions
