## ADDED Requirements

### Requirement: Inbox recovery preserves a single destination
A Durable redrive SHALL atomically close one eligible poisoned episode and schedule only its original unconsumed delivery. It SHALL revalidate immutable bytes, contract proof, recipient, active subscription or exact original wait, eligibility, capacity and owner authority. It SHALL preserve event and delivery IDs, order, cause, correlation and the frozen audience.

#### Scenario: Capturing the exclusive destination
- **WHEN** an exclusive handoff fails or the store poisons the exclusive delivery
- **THEN** the store SHALL capture the exact candidate instance, WaitId and revision under the owner fence
- **AND** it SHALL NOT infer a missing binding from a later lookup.

#### Scenario: Reserving the original destination
- **WHEN** a redrive succeeds
- **THEN** the store SHALL persist a new generation, pending reservation, destination restriction, wake, command receipt and audit in one transaction
- **AND** prior attempts, outcomes and deduplication SHALL survive.
- **AND** the consumer SHALL recheck the destination at consumption.

#### Scenario: New observers and a competing timeout
- **WHEN** an operator retries a failed delivery after membership changes and the bound exclusive wait times out before consumption
- **THEN** no new observer or later wait receives it and the expired destination cannot be resumed, even when no future wait occurs. The transition or a bounded durable sweep releases capacity once and opens a single closure-only episode

#### Scenario: A shared wait times out
- **WHEN** one wait on a still-live subscription expires during repair
- **THEN** its subscription delivery remains available for the next eligible occurrence

#### Scenario: Capacity and stale claims
- **WHEN** the target is full or an active claim, stale owner, ambiguous binding or missing proof prevents safe repair
- **THEN** the operation leaves the original episode open without any new pending work or partial reservation

#### Scenario: Recovery crashes
- **WHEN** a host dies immediately before or after a successful redrive commit
- **THEN** recovery sees either the original failure or exactly one discoverable new generation and rejects stale writes from older attempts

### Requirement: External publication recovery preserves dispatch identity
Only committed external workflow-event publications SHALL qualify for outbox redrive. The store SHALL preserve the original publication, payload, contract, destination proof and EventId, fence prior claim attempts and atomically make one new dispatch generation eligible. An uncertain send SHALL require verified downstream deduplication or reconciliation proving safe resend. Internal work SHALL remain outside event administration.

#### Scenario: Transport proof on reclaim
- **WHEN** a dispatcher considers a redriven publication
- **THEN** the dispatcher SHALL filter before claim by the pinned transport mapping
- **AND** on every reclaim and immediately before every resend verify the immutable destination and continuing safety evidence
- **AND** block changed destinations and expired evidence
- **AND** a negative lookup without fencing or quiescence of prior senders is insufficient.

#### Scenario: Lost acknowledgement
- **WHEN** an earlier send could have reached a sink with no proven duplicate protection or reconciliation
- **THEN** the operator cannot blindly resend it and can record a reconciled resolution without reporting a new send

#### Scenario: Dispatcher replacement after scheduling
- **WHEN** another host would dispatch through a changed destination or a prior sender may still act after deduplication coverage expires
- **THEN** no unsafe resend occurs and failure remains inspectable while mere absence of local support defers

#### Scenario: Stale failure write
- **WHEN** a previous generation attempts settlement after a redrive
- **THEN** the provider rejects the stale attempt without changing current eligibility, budget or outcome

#### Scenario: Producer completed
- **WHEN** a verified recoverable publication remains after its publishing workflow completes
- **THEN** dispatch can retry that publication under its original identity without reactivating the workflow or changing an internal continuation

### Requirement: Maintenance preserves unresolved evidence
Poison SHALL release its pending capacity once and retain evidence, identity and all referenced data needed for repair. Maintenance SHALL protect open episodes, pending redrives, active claims and shared references. Disposal after settlement SHALL require the existing retention and reference checks and preserve duplicate decisions, previous dispositions, command receipts and required audit history.

#### Scenario: Shared payload survives a sibling resolution
- **WHEN** an operator closes one failed recipient and another still needs its payload
- **THEN** cleanup cannot remove the shared data or erase prior consumption and duplicate detection

## MODIFIED Requirements

### Requirement: Outbox delivery is adapter-driven and at-least-once
Outbound durable application events SHALL flow through the external outbox pump and the
application-shaped `IWorkflowEventDispatcher`, never through a provider record callback or broker
SDK owned by OrcaCore.

#### Scenario: Contract checks across all cases
- **WHEN** certifying a provider transaction or recovery path against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The dispatcher SHALL receive only `WorkflowOutboundEvent` and return the
closed `Succeeded`, `RetryableFailure`, or `PermanentFailure` result. Success marks the record
dispatched. A retryable failure or adapter exception retains retryability only below the durable
external publication failure limit under DU-083. Cancellation releases the claim and
permanent failure commits observable poison. Ambiguous send recovery SHALL reuse the same outbound
`EventId`. Internal continuation records SHALL use their own runtime pump and SHALL never reach the
application dispatcher.

The runtime SHALL partition one logical outbox into continue-only, workflow-event-only, the three DAG child kinds dag-child-start-v1/dag-child-join-v1/dag-child-cancel-v1, DAG-role-only dag-run-ready-v1, and remaining internal dispatch. Every durable host SHALL install the dedicated three-child-kind pump regardless of dispatcher/DAG role. A role-free host SHALL NOT claim ready records. IMessageDispatcher remains the internal dispatch port, not a compatibility transport or DAG runtime pump; its selector SHALL exclude all six reserved kinds. IWorkflowEventDispatcher SHALL receive only workflow-event. Wrong-lane records SHALL release/reject before callback or acknowledgement, never silently become Dispatched. Trusted owner coordinates SHALL survive malformed payloads; poison/retry SHALL preserve uncertain admission. Ready hints SHALL use existing outbox records with null progression recipient or exact boot-host observer recipient/subscription. Subscribe-and-version-recheck plus atomic append notifications SHALL close lost-wake races; delivery acknowledgement SHALL NOT release admission.

Addressed observer hints SHALL have an exact trusted subscription coordinate. Expired/unsubscribed dead boot-host observers SHALL be pruned within the bounded maintenance interval or after an active claim expires, without removing unaddressed progression, child, poison or uncertain admission records. Observer maintenance SHALL NOT count as business pending-message pressure. Unaddressed ready work SHALL remain recoverable on any capable DAG host.

The three child kinds and unaddressed ready hints SHALL count as internal DAG pressure; addressed observers SHALL have separate operational counters/gauges and SHALL NOT count as external/business backlog. Exact WorkflowOperationalPressure additions and gauge names SHALL use existing operational snapshot/stuck-refresh APIs without adding application enumeration. DAG stream/checkpoint/stuck projections SHALL derive from committed heads and preserve existing workflow semantics.

Unaddressed dag-run-ready-v1 hints SHALL acknowledge bounded validated/coalesced scheduler wake acceptance, not mapper completion or child admission. No ready claim SHALL span mapper evaluation. DAG-role hosts SHALL continuously page authoritative nonterminal-run discovery, wrapping after every full pass with at most five seconds between passes, so acknowledged/lost/poisoned hints and death during evaluation do not erase Ready work. Addressed observer/child acknowledgements SHALL keep their distinct hub/committed-transition rules. DG-P24 SHALL certify these boundaries on real PostgreSQL and SQL Server.

#### Scenario: Local commit succeeds before external delivery
- **WHEN** workflow progression and one outbound application event commit before the broker send
- **THEN** dispatcher retry proceeds independently with the same complete event identity and cannot roll back the committed workflow transition

#### Scenario: Host fails after broker send
- **WHEN** external dispatch succeeds but the host fails before committing its acknowledgement
- **THEN** the next claim may resend the same `EventId` and the system makes no exactly-once transport claim

#### Scenario: Internal continuation is claimed
- **WHEN** the continuation pump claims runtime-owned work
- **THEN** no `IWorkflowEventDispatcher` invocation or external broker mapping occurs

#### Scenario: Wrong runtime lane cannot acknowledge a DAG record
- **WHEN** an application or IMessageDispatcher pump receives a DAG record
- **THEN** it releases/rejects the claim without invoking the transport or marking Dispatched

#### Scenario: Durable host has no DAG role
- **WHEN** the every-host child pump has a terminal child to join
- **THEN** it progresses the join but never claims a dag-run-ready-v1 record

#### Scenario: Dead observer notice is purged without losing progression
- **WHEN** a boot host dies and its subscription and any claim lease expire
- **THEN** bounded maintenance removes only its addressed notices and preserves every unaddressed/child/poison admission record
