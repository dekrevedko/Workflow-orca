## ADDED Requirements

### Requirement: Workflow handles expose durable terminal snapshots independently of output

The shared `WorkflowInstanceHandle` SHALL expose `ValueTask<WorkflowInstanceSnapshot> WaitForTerminalAsync(CancellationToken cancellationToken = default)`. Resultful handles SHALL inherit it. Durable handles SHALL support it for newly started, replayed and reopened instances, including resultless workflows. With a live token, Ephemeral handles SHALL reject this member with `NotSupportedException`.

#### Scenario: A workflow ends without a successful output

- **WHEN** a Durable caller observes failure, timeout, cancellation or termination
- **THEN** the caller receives the corresponding snapshot even when a typed output wait would throw, and the operation neither decodes business output nor creates a synthetic result

#### Scenario: Foreground and hosted visits compete

- **WHEN** a committed start returns a handle before the first wait is registered or a hosted worker later rejects a duplicate registration
- **THEN** accepting the start guarantees neither immediate wait registration nor synchronous delivery of the worker's exception
- **AND** an inline rejection on the creating visit retains its existing exception, while terminal observation of the failed instance reports its committed failure

#### Scenario: The caller supplies a cancelled token

- **WHEN** a pre-cancelled token is passed on either handle mode
- **THEN** observation reports cancellation with that token before mode dispatch, subscribing or reading, including for an already terminal workflow

#### Scenario: Observation boundaries stay distinct

- **WHEN** an Ephemeral caller invokes the new member with a live token, or a Durable caller requests physical settlement with a live token
- **THEN** the unsupported mode reports NotSupportedException without registering a waiter
- **AND** existing output waiting, Ephemeral settlement, state access and DAG terminal observation retain their separate contracts
