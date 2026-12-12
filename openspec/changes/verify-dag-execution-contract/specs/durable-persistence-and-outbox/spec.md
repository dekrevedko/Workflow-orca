## ADDED Requirements

### Requirement: DAG cancellation separates new appends from replay

The provider SHALL accept a fresh cancellation barrier only from Running under the normal version, purpose, fence, closure and payload rules. Identical receipts SHALL retain their original result. Existing V1 histories SHALL remain readable.

#### Scenario: An operation returns after a turn change
- **WHEN** a previously committed operation is retried with the same identity and fingerprint
- **THEN** the provider returns its original version without another append or outbox write, and conflicting content under that identity remains an integrity conflict

#### Scenario: A new command observes an existing barrier
- **WHEN** the host observes CancellationRequested before or during a turn
- **THEN** it returns AlreadyRequested without advancing the stream, and a terminal run continues to return AlreadyTerminal

#### Scenario: A fenced caller supplies an empty second barrier
- **WHEN** an otherwise valid new cancellation append targets a cancelling or integrity-faulted run even with no changed nodes
- **THEN** the provider rejects the operation as DAG_PROTOCOL_INVALID without changing the journal, checkpoint or outbox

#### Scenario: Historical records contain a redundant barrier
- **WHEN** a previously valid V1 history with a redundant empty barrier is read or replayed
- **THEN** the history keeps its stored versions and remains readable without migration
