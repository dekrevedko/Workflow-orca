## Purpose

Define exact ephemeral continuation ownership across retry, committed progress and timer unwind.

## Requirements

### Requirement: Ephemeral resumed events preserve optional causation
The ephemeral runtime SHALL preserve incoming event contract/version, EventId,
CorrelationId, nullable CausationEventId, occurrence time and fixed-codec payload
through wait delivery, delay and resource parking until the first admitted business
step consumes the resumed event.

#### Scenario: Contract checks across all cases
- **WHEN** checking a continuation boundary against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

EventEnvelope SHALL expose the cause through a
get-only nullable EventId property, retain no public constructor or setter, and
preserve its existing five-argument internal constructor through an internal
cause-carrying overload. A null cause SHALL remain null and SHALL NOT be replaced
by the resumed event's own identity. Sequential per-target internal routing SHALL
distinguish equal event bytes from changed observable causation. This does not
add public ephemeral ingress or durable/global routing guarantees.

#### Scenario: A typed or payloadless event resumes a wait
- **WHEN** a structural or dynamic wait accepts an event with an optional cause
- **THEN** its first admitted step receives the exact detached metadata/payload,
  and a following step receives no resumed event

#### Scenario: A cause changes on a repeated internal event identity
- **WHEN** one target has accepted an event and a sequential repeat changes only causation
- **THEN** it reports an internal EventConflict without consuming the successor wait

### Requirement: Precommit timer retry releases discarded registrations
A failed ephemeral Delay continuation that has not committed irreversible progress
SHALL remain retryable. Rewinding its structured graph SHALL first cancel and release
only exact waits, reservations and timers registered by that discarded turn. Unaffected
pre-existing records SHALL remain owned. Captured callbacks for cancelled records
SHALL NOT advance a newly allocated same-fiber occurrence. Physical resource work
SHALL retain its independently governed lifetime and exact grant authority.

#### Scenario: A sibling throws after another child parks
- **WHEN** a retryable timer turn creates a child wait or delay and a sibling selector throws
- **THEN** the discarded registration cannot remain addressable or fire a replacement early,
  and the retry creates a fresh correctly owned registration

### Requirement: Timer continuation faults preserve irreversible progress
The ephemeral runtime SHALL NOT rewind or replay an already committed step attempt,
child result, merge, event or timeout when a later structural callback fails.

#### Scenario: Contract checks across all cases
- **WHEN** checking a continuation boundary against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

An
attempt that acquired physical capacity and consumed resumed-event authority SHALL
be fenced against automatic timer rewind even if later attempt setup fails. An
ordinary escaping fault after such progress SHALL publish the current owning boundary
failure and suppress later business work. Instance/host cancellation SHALL retain
its terminal authority without restoring prior event eligibility. The internal engine's FireDueTimersAsync
SHALL honor caller cancellation before its lane delegate starts; after admission,
an accepted instance's callback SHALL remain owned independently of that local
observer. A successfully fired timer SHALL be discharged before cancellable later
observation, and interruption SHALL release only unprocessed batch claims.

#### Scenario: A structural selector throws after a completed step or merge
- **WHEN** a timer callback has committed progress and the following selector throws
- **THEN** committed state/results remain selected once and the owning failure is published

#### Scenario: A manual timer observer cancels during a due batch
- **WHEN** caller cancellation wins before delegate entry or after an accepted callback starts
- **THEN** admitted work is not rewound, each completed timer stays discharged, and a later
  dispatch can claim the unprocessed timers without replaying completed work

### Requirement: Committed wait timeout never restores its event arm
A structured ephemeral wait timeout SHALL mark its exact runtime record committed
at the owning graph failure cut. Later failure or cancellation SHALL NOT restore
that wait, correlation ownership, pending-event eligibility or event arm. Correlation
release SHALL occur exactly once when its callback unwinds, including exceptional
unwind. A lower-level callback that fails before committing its timeout SHALL retain
the existing rollback of its wait, signature and eligible buffered events.

#### Scenario: A callback fails after an outcome join from timeout
- **WHEN** an irreversible child timeout leads to a merge and a later structural fault
- **THEN** the join remains selected once, no old wait is resurrected, and the current
  owning failure and settlement remain observable

#### Scenario: Cancellation interrupts a committed timeout callback
- **WHEN** an instance or host terminal signal interrupts after the timeout commit
- **THEN** the old event arm stays consumed and exact reservation release precedes callback completion
