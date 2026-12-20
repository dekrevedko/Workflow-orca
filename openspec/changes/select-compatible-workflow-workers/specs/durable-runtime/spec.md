## ADDED Requirements

### Requirement: Compatible workers alone advance business execution
A Durable worker SHALL recheck its exact installed capabilities, store incarnation and live execution grant before business execution. Missing support on that worker alone SHALL leave accepted work available to an eligible peer without parking, poisoning, consuming the final wake or charging policy attempts. An unresolved start under the event routing outcomes requirement is permanently incompatible only with affirmative evidence independent of this worker's local inventory.

#### Scenario: A v1 worker polls a v2 start
- **WHEN** a callback has accepted v2 and a worker with v1 for the same ID encounters the pending start first
- **THEN** the original intent and event remain intact and a later v2 worker can materialize one compatible instance without broker redelivery

#### Scenario: All matching executors are offline
- **WHEN** a workflow deadline or cancellation becomes due during absence of the required version
- **THEN** control election, stale-owner fencing and independently authorized cleanup progress, and pending business work cannot bypass the elected control
