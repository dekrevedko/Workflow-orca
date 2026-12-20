## ADDED Requirements

### Requirement: Failed event deliveries are classified independently
Durable SHALL classify each accepted obligation independently. A proven permanent error or exhaustion of bounded delivery retries before consumption SHALL stop automatic attempts for that generation and open one dead letter. Missing local readers, incompatible workers, ordinary contention, age or absence of a matching wait SHALL NOT exhaust retries.

#### Scenario: Closing a delivery to a terminal recipient
- **WHEN** a Durable recipient is terminal
- **THEN** Durable SHALL record the delivery as undeliverable with one closure-only episode, release pending capacity once and reuse an already open poison episode without erasing its reason.

#### Scenario: Local delivery failure
- **WHEN** an Ephemeral delivery fails
- **THEN** Ephemeral SHALL isolate the failure and expose diagnostics within its existing local lifetime without durable operator commands.

#### Scenario: Early reply and an unsupported worker
- **WHEN** an accepted reply has no waiter or the polling host lacks the required reader
- **THEN** the reply stays pending and visible across restarts without consuming a failure attempt

#### Scenario: Broker redelivery and independent outcomes
- **WHEN** a transport retries after durable acceptance and one observer has exhausted retries
- **THEN** the identical envelope is Duplicate, only the failed copy has an open dead letter, and a sibling already consumed stays consumed

#### Scenario: Failure after consumption
- **WHEN** a workflow step fails after the matching transition commits
- **THEN** workflow policy handles the failure and no new delivery is created

#### Scenario: Local subscriber failure
- **WHEN** one Ephemeral subscriber fails after local admission
- **THEN** unaffected subscribers progress and no broker acknowledgement or persistent recovery obligation is created
