## ADDED Requirements

### Requirement: A provider grants exclusive execution authority
Exactly one authority record SHALL exist per store incarnation and workflow stream InstanceId. Creation SHALL bind the governance partition immutably. Host configuration SHALL NOT split the authority key. Each acquisition or takeover SHALL issue a strictly increasing epoch bound to a unique worker boot identity. A grant SHALL have a renewable expiry and revision. Only a fresh store incarnation isolated from prior writers SHALL resume a restored copy.

#### Scenario: Renewal and expiry
- **WHEN** a host renews, releases or attempts to reuse a grant
- **THEN** renewal and release SHALL compare the exact live grant, revision and current provider time under serialization. A grant SHALL be invalid at expiry
- **AND** stale operations SHALL never resurrect authority, including after cold eviction, ContinueAsNew, compaction, same-host restart or restore.

#### Scenario: Provider startup and store selection
- **WHEN** a store accepts workflow execution
- **THEN** PostgreSQL and experimental SQL Server SHALL use native first-create schemas, journal digest checks, authoritative time under exclusion, expiry discovery and conditional transactions
- **AND** InMemory SHALL enforce equivalent ordering within one shared development store
- **AND** a writer incapable of the protocol SHALL be excluded before accepting work. No role SHALL silently fall back to a version-only write.

#### Scenario: Host configuration disagrees
- **WHEN** two hosts address the same stream with different governance partitions
- **THEN** only the bound partition SHALL be eligible and the incompatible host SHALL fail before grant or dispatch without creating a second key

#### Scenario: Reacquisition without a stream change
- **WHEN** A pauses, B takes epoch 42 after 41 expires and A resumes with the same expected workflow version
- **THEN** A's renewal, release, dispatch authorization and mutation SHALL all fail even if B has not changed the workflow
- **AND** the next grant after B releases SHALL have a greater epoch even when A reacquires

#### Scenario: The old worker loses its renewal response
- **WHEN** a worker cannot prove its current ownership
- **THEN** it SHALL stop new dispatch, signal affected local work, retain physical accounting and reconcile before acting again
- **AND** a worker unable to process control requests SHALL NOT indefinitely renew through a separate healthy heartbeat

### Requirement: Conditional writes serialize with takeover and control
Every owner-authorized decision SHALL compare the live grant, control revision and pending intents, expected position and version, relevant absolute deadlines and exact operation, dispatch or obligation predicates in the same serialization domain as the write. The provider SHALL order grant changes, control registration, these checks and the resulting records atomically.

#### Scenario: Concurrent writers
- **WHEN** a provider attempts any write, including a grant, claim or control change, even if rejected at expiry
- **THEN** stale owners SHALL NOT write checkpoints, workflow events, inbox matches, successor records, governance effects or notices
- **AND** external admission and exact control intent registration MAY occur independently but SHALL NOT advance the interpreter
- **AND** grant bookkeeping SHALL NOT advance the workflow version.
- **AND** All writers SHALL acquire shared route and binding keys, sorted instance authorities, workflow records, governance and claim records in that order where applicable
- **AND** changed dependencies SHALL cause a fresh ordered attempt
- **AND** an observed expiry rejection SHALL persist a nondecreasing provider time floor or irrevocable retirement before acknowledgement.

#### Scenario: Rollback of clock after a rejected renewal
- **WHEN** provider time moves backwards after a worker received an expired-grant rejection
- **THEN** no operation SHALL reuse that grant even without an intervening takeover

#### Scenario: A transaction waits across takeover
- **WHEN** an old result is sent before takeover but its write acquires serialization after takeover
- **THEN** the provider SHALL reject the old authority even if a separate activity check succeeded earlier
- **AND** if the result instead commits first, the successor SHALL observe it and avoid redispatch

#### Scenario: A remote stop arrives before a result
- **WHEN** a stop intent is stored while the active body finishes
- **THEN** the owner SHALL re-evaluate that control before the next ordinary decision and the provider SHALL reject any stale result bypassing that intent

### Requirement: Claims have separate fenced dispositions
Every timer, continuation and application outbox claim SHALL have a unique attempt identity, expiry and an exact conditional disposition. A workflow owner SHALL NOT gain claim authority from its epoch. A claim SHALL NOT grant workflow advancement authority. Acknowledgement or release SHALL compare the current unexpired claim attempt and require its appropriate durable disposition.

#### Scenario: Recovery during a batch
- **WHEN** a claimant loses ownership, a batch is cancelled or one record fails
- **THEN** lost-owner discovery SHALL take over the outstanding duty without letting an old claim undo a new assignment
- **AND** batch cancellation or a failed record SHALL leave unrelated entries independent and every unfinished claim released if possible or durably recoverable.

#### Scenario: An advanced timer client holds only a TimerId
- **WHEN** the same process reclaims a timer and a legacy client attempts an unfenced claim, completion or release on the new store
- **THEN** the provider SHALL reject the operation explicitly before mutation and SHALL NOT infer current claim authority from the TimerId

#### Scenario: A delayed timer release reaches the provider
- **WHEN** a worker pauses after a client-side time check and a successor reclaims the timer before release
- **THEN** the old acknowledgement and release SHALL leave the replacement claim untouched

#### Scenario: A batch is interrupted
- **WHEN** the first acknowledgement fails or the host reaches its drain limit with unentered siblings
- **THEN** no unrelated failure SHALL cancel a running workflow and each unfinished record SHALL be accounted for by exact release or bounded recovery without losing a durable signal

### Requirement: Revoked dispatches can report physical return
The store SHALL bind each durable dispatch to its original supervisor, store incarnation, InstanceId, boot, epoch, generation, operation, attempt and unique dispatch ID. It SHALL accept an authenticated append-only return receipt from that supervisor against the original identity even after revocation or terminal publication.

#### Scenario: A late return races disposition
- **WHEN** the supervisor reports physical return
- **THEN** receipt recording SHALL serialize with disposition, reject substitutions, deduplicate identical submissions and retain a recoverable wake while a decision is pending
- **AND** it SHALL convey no workflow, grant, result, successor or resource authority.

#### Scenario: A revoked worker finishes rollback
- **WHEN** B takes over, A returns and A's receipt acknowledgement or notification is lost
- **THEN** B SHALL recover the exact receipt by rereading the store and a repeat submission SHALL have no additional effect
- **AND** an attempt to name a successor dispatch SHALL fail and a late receipt after terminal publication SHALL leave the outcome and all tickets unchanged
