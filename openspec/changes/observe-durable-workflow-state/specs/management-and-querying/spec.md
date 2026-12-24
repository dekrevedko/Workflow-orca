## ADDED Requirements

### Requirement: Durable workflow termination is passively observable

A Durable terminal wait SHALL return the detached committed snapshot of the bound instance only at Completed, Failed, TimedOut, Cancelled or Terminated. It SHALL observe without acquiring execution authority, driving work, sending commands, acknowledging deliveries, extending retention or waiting for physical cleanup.

#### Scenario: A worker wins the first activation

- **WHEN** a start returns a handle while another activation owns execution or a control call acknowledges CancellationRequested
- **THEN** Pending, Running, Waiting and CancellationRequested remain nonterminal and the observer waits for a committed terminal snapshot even when no output is defined

#### Scenario: Terminal publication races the first read

- **WHEN** the instance finishes before subscription, during the first read or between that read and suspension
- **THEN** the wait subscribes before the first authoritative read, covers the race by rechecking and returns the terminal snapshot including its original binding, outcome and failure details as applicable

#### Scenario: No local hint is available

- **WHEN** a remote worker commits or a hint is missed, duplicated or stale
- **THEN** each pending authoritative read schedules the next read within one second of completion subject to provider and scheduler availability, with earlier reads permitted for matching hints
- **AND** each wait serializes reads, coalesces signals and never treats a hint as proof or performs catch-up bursts

#### Scenario: A caller cancels while another remains

- **WHEN** one caller cancels, the observing host stops or the owning service provider is disposed
- **THEN** each affected wait signals cancellation to its outstanding read, schedules no more reads and releases its subscription and timers when that read returns, even if the provider delays cancellation
- **AND** caller cancellation affects only that caller and preserves the caller token, with no effect on workflow execution or other observers

#### Scenario: A terminal read races cancellation

- **WHEN** the wait checks cancellation after an authoritative read and before choosing its result
- **THEN** cancellation already observed wins over that snapshot, and a selected terminal result survives later caller cancellation

#### Scenario: Observation cannot read its instance

- **WHEN** the projection is missing on any read or another query fails
- **THEN** the wait releases its resources, reports WorkflowInstanceNotFoundException for the missing projection and propagates other query failures without manufacturing terminal state or silently retrying
