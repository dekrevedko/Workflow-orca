## Purpose

Define the durable execution semantics for the state-driven OrcaCore runtime, including persistence, rehydration, and long-running workflow behavior.
Ordinary resource waits and dispatch grants follow exact occurrences and physical activity.

## Requirements

### Requirement: Durable mode persists runtime-owned state for rehydration
The durable runtime SHALL persist workflow business payloads, fiber-local payloads, fibers, scopes, scheduling state, waits, owned obligations, and pending merge results through a store contract so every committed execution position can be rehydrated after host restart.

#### Scenario: Host restarts while an instance is suspended
- **WHEN** a durable workflow instance is resumed after process restart
- **THEN** the runtime reconstructs the instance from the complete committed envelope instead of relying on prior in-memory objects or recomputing ownership from cursor paths

### Requirement: Durable instances remain bound to definition version
The durable runtime SHALL bind each instance to its definition identifier, positive authored version, workflow mode, compiler format version, fixed codec format `orcacore-json-v1`, typed input/output contract, and immutable structural fingerprint.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Resume SHALL fail with typed diagnostics when the exact binding is unavailable or incompatible. The fingerprint SHALL cover inspectable authored structure and codec format only and SHALL exclude the other distinct binding values plus compiler acceptance/fairness limits; changing selector/projector/merge/output code, step construction/configuration, DAG mapping, or external-request construction SHALL require a new version and SHALL NOT use an author fingerprint contributor. A host SHALL retain every compiler format referenced by a nonterminal durable instance until the instance terminalizes or is explicitly migrated. Before a released package or durable-data compatibility contract exists, a format bump MAY be a hard cutover when no supported persisted instance exists.

#### Scenario: New definition version is deployed
- **WHEN** an older durable instance resumes after a newer version has been registered
- **THEN** the runtime resolves the exact bound definition or fails explicitly instead of selecting the newer version

#### Scenario: Graph changes under the same definition version
- **WHEN** registration or resume observes a fingerprint different from the fingerprint bound to the identity/version
- **THEN** the operation fails with a typed fingerprint conflict before executing an instruction

#### Scenario: Bound compiler format remains in use
- **WHEN** a nonterminal instance references an older supported compiler format after a newer format is deployed
- **THEN** the host retains or explicitly migrates that format binding rather than retiring it solely because the current compiler changed

### Requirement: Durable mutation is crash-safe
The durable runtime SHALL expose only the last committed durable state after a crash and SHALL not leak partially applied transitions across restart boundaries.

#### Scenario: Host crashes during advancement
- **WHEN** execution fails after computation but before durable commit completes
- **THEN** rehydration restores the last committed state only

### Requirement: Serialized execution survives eviction and reactivation
The durable runtime SHALL preserve a single logical mutator across eviction and reactivation. Each interpreter entry SHALL acquire or reuse the sole live provider-fenced grant for that store and instance. A stream version alone SHALL NOT authorize entry. Inline drive, cold lookup, matching, timer firing, DAG child activation, redrive and continuation workers SHALL share that owner. A worker SHALL validate the exact definition and plan before admitting business work.

#### Scenario: Evicted instance is resumed under load
- **WHEN** an idle durable instance is evicted and then receives new work concurrently
- **THEN** reactivation still results in a single valid serialized mutation stream for that instance

#### Scenario: Two hosts find the same runnable position
- **WHEN** A owns a live attempted step and B obtains a duplicate continuation for that position
- **THEN** B SHALL NOT enter a second body, mutate the failure budget or acknowledge the last recovery path merely because A is active
- **AND** unrelated instances SHALL remain eligible for distribution

#### Scenario: A callback or older worker encounters the workflow
- **WHEN** a definition-less host accepts an event or a worker lacks the required definition at first runtime lookup
- **THEN** acceptance SHALL retain the inbox and recoverable handoff for an eligible host without executing or parking the workflow as poison
- **AND** staged definitions SHALL be installed and provider binding checked before the first eligible DAG child admission or cold execution

### Requirement: Optional resource governance applies after rehydration
When resource governance is enabled, the durable runtime SHALL restore per-instance admission state and every persisted durable lease obligation before admitting work. Host-local execution throttles SHALL apply only while a business-step attempt runs. Durable lease queueing, held, marked, ambiguous, and quarantine state SHALL preserve exact cross-host lifetime and SHALL NOT be reconstructed from elapsed time alone.

#### Scenario: Rehydrated instance competes for capacity
- **WHEN** a durable instance resumes with runnable steps and a pending or held lease scope
- **THEN** host-local step admission and persisted resource admission each apply according to their distinct lifetime without double-granting or losing the obligation

### Requirement: Durable envelope records the complete structured execution state
The versioned envelope SHALL retain the complete structured execution state described below.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The versioned durable envelope SHALL persist parent/child fibers, the scope hierarchy for accepted root fan-out and lexical resource scopes, scheduling/path-token state, `ForEach` admitted-item and next-admission state, fixed-codec-detached private payloads, branch/item results awaiting merge, normalized bounded `ForEach` snapshots and item identities, workflow and active step deadlines, `StepOperationId` occurrence coordinates, durable retry-policy `AttemptNumber`, in-flight dispatch marker, owned lease obligations, definition identity/version/structural fingerprint, continue-as-new generation, and compiler/envelope/codec format versions. It SHALL NOT persist a branch or live-fiber admission resource.

#### Scenario: Host restarts with nested scopes
- **WHEN** a host restarts while parent, branch, and item fibers are runnable or parked at different scopes
- **THEN** the runtime reconstructs exact positions, private state, results, deadlines, ownership, and deterministic scheduling without re-running selectors already committed

#### Scenario: Envelope format is unsupported
- **WHEN** persisted execution state uses an unknown or retired envelope format
- **THEN** the runtime parks or rejects the instance with an explicit diagnostic instead of guessing

#### Scenario: Scope inside a loop is rehydrated
- **WHEN** a checkpoint records another occurrence of the same authored scope in a loop
- **THEN** occurrence coordinates distinguish its step operations, item identities, and obligations from prior iterations

### Requirement: Scope transitions and effects commit atomically
Any transition that creates, blocks, completes, cancels, joins, merges, times out, acquires, quarantines, or releases fibers/scopes SHALL atomically commit the updated envelope with corresponding workflow facts, typed output, obligation changes, outbox records, and continuation signals.

#### Scenario: Branch completion makes a scope joinable
- **WHEN** the final required branch or item result commits
- **THEN** the result, joinable scope state, cleanup facts, and continuation signal commit as one transition

#### Scenario: Commit loses an optimistic concurrency race
- **WHEN** two hosts attempt to commit advancement for the same instance
- **THEN** at most one transition commits and the loser reloads the complete envelope before retrying with the same logical occurrence identities

### Requirement: Development refactor does not retain cursor execution
The structured-fiber runtime SHALL replace the cursor split/join executor as one execution path. It SHALL NOT select between cursor and fiber interpreters based on persisted instance shape.

#### Scenario: Development store contains a cursor envelope
- **WHEN** a store created before the structured-fiber refactor contains an old cursor envelope
- **THEN** the runtime rejects it with a format diagnostic and development operators reset or recreate that data

### Requirement: ContinueAsNew requires a quiescent root scope
`ContinueAsNew` SHALL be valid only from the durable root builder after every lexical resource scope has exited, when the root fiber is the sole nonterminal fiber and no active descendant scope or outstanding owned obligation exists.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Runtime violation SHALL fail with `SFE-RUN-001` without changing generation, replacement state, or ownership. A valid rollover SHALL atomically increment generation, install replacement state, derive new occurrence identities, and inherit the original absolute workflow deadline without resetting it.

#### Scenario: Root requests rollover with an active scope
- **WHEN** a stale or hand-built plan evaluates continue-as-new while a descendant scope, wait, timer, child, resource ticket, quarantine, or pending cleanup remains active
- **THEN** rollover is rejected, the instance fails with `SFE-RUN-001`, and existing generation and ownership remain unchanged

#### Scenario: Quiescent root rolls over
- **WHEN** the sole runnable root executes continue-as-new with no outstanding scope or obligation
- **THEN** one atomic transition increments generation, installs replacement state, and creates distinct new-generation operation identities

### Requirement: Wait residency is runtime-owned
Durable `Wait(eventContract, correlation[, timeout])` SHALL persist descriptor/version matching state, pending inbox ownership, and continuation position and MAY evict any parked instance for later rehydration.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Hot/cold residency SHALL be a host decision and SHALL NOT require another authored node, broker redelivery, or change workflow semantics. Accepting a matching event SHALL commit a continuation for a cold instance, and a definition-owning pump SHALL restore the exact bound definition/version/fingerprint before applying it.

#### Scenario: Long-running wait is parked
- **WHEN** a durable workflow remains at `Wait` across host eviction or restart
- **THEN** the runtime restores the same matching registration and continuation position without a public `WaitLong` distinction

#### Scenario: Event matches a cold wait
- **WHEN** durable ingress accepts an event matching a persisted wait whose instance is not resident
- **THEN** a definition-owning pump rehydrates the exact instance and applies the accepted event once

#### Scenario: Wait event races its timeout
- **WHEN** an event and the optional structural wait timeout race
- **THEN** one committed winner cancels the losing event/timer obligation and timeout fails the current root, branch, or item with `WorkflowWaitTimeoutException`

### Requirement: Durable structured fan-out reuses committed inputs and results
Durable root `Parallel` and bounded root `ForEach` SHALL reconstruct scope progress exclusively from committed authored branch definitions, the committed item snapshot, stable branch/item identities, terminal results, and merge state.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

A `ForEach` selector SHALL commit one finite fixed-codec-detached snapshot before any item admission and SHALL NOT run again after that commit. Every fixed `Parallel` branch fiber SHALL exist at scope start and runnable branches SHALL be selected for tokens in authored order; items SHALL be admitted by index under the lower host/node limit. Host-local execution-path tokens SHALL NOT be persisted as capacity claims; after restart the runtime SHALL restore every unfinished fixed branch and re-admit unfinished items in deterministic order without a live-fiber capacity claim. A merge SHALL commit at most once from the complete persisted ordered inputs.

#### Scenario: Host fails after item snapshot commit
- **WHEN** a durable host restarts before all selected items are terminal
- **THEN** it reuses the committed detached snapshot, does not invoke the selector again, and re-admits unfinished item identities in index order

#### Scenario: Host fails after final result before merge
- **WHEN** every required terminal result committed but the merge transition did not
- **THEN** replay evaluates one merge from the persisted ordered inputs without rerunning completed branch or item bodies

#### Scenario: Host fails after merge commit
- **WHEN** the merge transition committed before the host stopped
- **THEN** replay observes the replacement parent state and does not evaluate the merge again

#### Scenario: Empty item snapshot commits
- **WHEN** the selected finite item snapshot is empty
- **THEN** no item fiber is admitted and the selected merge commits once with an empty ordered collection

### Requirement: Durable runtime is the complete application facade
The durable runtime SHALL implement the full application facade defined below.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The durable runtime SHALL implement the shared ordinary facade of application-configuration definition staging, typed exact-reference handle lookup, explicit low-level registration, idempotent typed start/reopen, self-routing durable event acceptance/continuation, durable outbound event dispatch, detached snapshot/root-state/output queries, cancellation request, and termination without requiring application callers to construct `DurableCommandProcessor`, raw commands, provider timestamps, or serialized provider payloads. It SHALL NOT add bulk selection/list/count/statistics, pause/resume, management retry, archive, purge, or history operations to the v1 application surface.

#### Scenario: Normal durable workflow runs
- **WHEN** an application interacts with a supported durable definition entirely through typed application facades
- **THEN** each accepted transition commits and progresses locally or records an at-least-once continuation handoff

#### Scenario: Raw protocol access is required
- **WHEN** a certified custom host needs command-level integration
- **THEN** it opts into the runtime-protocol package explicitly and the normal application facade remains unchanged

### Requirement: Definition registration is explicit, host scoped, and typed
The common `IWorkflowDefinitionRegistry` SHALL expose all four ephemeral/durable resultless/resultful registration overloads, four exact typed `GetRequiredHandle(reference)` overloads, and the corresponding typed handles.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Every definition family SHALL expose a state-opaque typed reference. `AddOrcaCoreDurableEngine` SHALL return a durable composition builder whose resultless/resultful `AddWorkflow` overloads stage already-built durable definitions. Before readiness or any continuation, timer, inbox, outbox, or DAG progression, the host SHALL preflight the complete staged batch and install it atomically; an exact duplicate identity/version/fingerprint is idempotent, while any incompatibility/conflict leaves the registry unchanged and starts no loop. A durable host SHALL return `HostIncompatible.EngineModeMismatch` for an ephemeral definition before any other compatibility check or mutation. For a durable definition, registration SHALL validate every statically inspectable lease request against the configured durable pool catalog and require `IWorkflowEventDispatcher` when `Publish` is present before fingerprint conflict or mutation; missing pools SHALL return `HostIncompatible.MissingDurableResourcePools` with all copied distinct ordinal-sorted names and missing dispatch SHALL return `HostIncompatible.MissingWorkflowEventDispatcher`. Selector-produced pool names SHALL be validated at runtime before queue/provider mutation. Start and exact-reference lookup SHALL NOT register as a side effect. An absent or stale exact reference SHALL throw `WorkflowDefinitionNotRegisteredException`. Provider-global `StartIdempotencyKey` SHALL bind definition identity/version/fingerprint and deterministic input bytes.

#### Scenario: Registered resultful definition is started
- **WHEN** a host registers a resultful durable definition and calls `StartOrGetAsync` with typed input
- **THEN** the returned handle preserves `TOutput` without exposing private workflow state or phantom generic arguments

#### Scenario: Start key is reused incompatibly
- **WHEN** one start key is reused with another identity/version/fingerprint or different deterministic input bytes
- **THEN** the facade returns `StartIdempotencyConflict`, creates no instance, and does not return the incompatible existing instance

#### Scenario: Ephemeral definition is passed to durable registration
- **WHEN** application code passes an ephemeral definition to the common registry owned by a durable host
- **THEN** registration returns `HostIncompatible.EngineModeMismatch` before pool validation, fingerprint comparison, or mutation

#### Scenario: Static lease request names an unavailable pool
- **WHEN** durable registration inspects one or more static requests whose pools are not configured on the host
- **THEN** it returns `HostIncompatible.MissingDurableResourcePools` before registry or provider mutation

#### Scenario: Published event has no dispatcher
- **WHEN** a durable definition contains `Publish` and the definition-owning host has no application `IWorkflowEventDispatcher`
- **THEN** registration/startup returns `HostIncompatible.MissingWorkflowEventDispatcher`, mutates no registry, and starts no progression loop

#### Scenario: Replacement host starts
- **WHEN** a host replacement stages the same definition set and begins processing cold instances
- **THEN** it atomically installs the exact definitions before claiming any continuation, timer, inbox, outbox, or DAG work

### Requirement: Accepted application events guarantee continuation
Every `Accepted` durable application event SHALL atomically persist its complete fixed-codec normalized envelope and self-routing intent before return.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

`WorkflowEventAcceptanceResult` SHALL be the closed `Accepted`/`Duplicate`/`Rejected(WorkflowEventAcceptanceRejection)` union, with exact rejection variants `EventConflict`, `DirectInstanceNotFound`, `DirectInstanceTerminal`, `StartConflict(StartIdempotencyConflict)`, and `FanoutLimitExceeded`. The same globally unique `EventId` with identical normalized bytes SHALL return `Duplicate`; changed normalized bytes SHALL return `Rejected(EventConflict)` and never overwrite the first envelope. Identity comparison SHALL precede current target-state validation. `Accepted` and identical `Duplicate` mean OrcaCore durably owns the event and are safe for broker acknowledgement; rejection or exceptional completion SHALL NOT claim ownership, and fanout rejection SHALL leave no partial target set. A definition-owning host MAY claim and drive matching targets inline; a definition-less ingress host SHALL persist the same route/inbox state and leave execution to a definition-owning pump. `NoActiveWait` SHALL NOT be a durable ingress result, and no accepted unmatched event SHALL be silently expired or deleted.

#### Scenario: Definition-owning host receives an event
- **WHEN** a local definition-owning host accepts an event that immediately matches one or more targets
- **THEN** the accepted envelope, fixed target/claim state, and continuation handoffs are committed once without exposing local driver status as another public result shape

#### Scenario: Definition-less host receives an event
- **WHEN** a callback host without the definition accepts a normalized event
- **THEN** it commits accepted route/inbox ownership and any continuation handoff, and a definition-owning pump later progresses each target exactly once logically

#### Scenario: Broker redelivers after acknowledgement uncertainty
- **WHEN** the caller repeats an accepted envelope after losing the acceptance response
- **THEN** identical normalized bytes return `Duplicate`, changed bytes return `Rejected(EventConflict)`, and no target consumes the identity twice

### Requirement: Event routing outcomes are typed
`IWorkflowEventIngress` SHALL expose payloadless and typed `AcceptAsync` overloads over one immutable envelope whose closed route is direct instance, definition/correlation, definition fanout, subscriptions with an optional exclusive reply definition, or exact-definition start-or-deliver.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Shared matching SHALL use the pinned member set and optional exact filter. Exclusive matching SHALL be exact ordinal and case-sensitive on event contract name/version and correlation. Correlation routing SHALL resolve at most one active wait by `(DefinitionId, event contract, CorrelationId)`; registering a second active exclusive wait for that key, including in one instance, SHALL fail with `AmbiguousWaitRegistrationException` before parking. Public input SHALL never contain wait sequence, fiber, scope, provider generation, checkpoint, or raw command identity.

#### Scenario: Correlation pair would become ambiguous
- **WHEN** a workflow attempts to register an active exclusive wait whose definition/contract/correlation key is already active
- **THEN** registration fails deterministically before parking, so delivery never chooses arbitrarily

#### Scenario: Live instance has no matching wait
- **WHEN** an event targets a live or cold nonterminal instance with no matching active wait
- **THEN** acceptance stores it in that instance's inbox and a later matching wait claims it without broker redelivery

#### Scenario: Event identity is redelivered
- **WHEN** the same target receives the same `EventId` with identical or different normalized envelope bytes
- **THEN** identical bytes return `Duplicate`, different bytes return `Rejected(EventConflict)`, and neither can satisfy another occurrence

#### Scenario: Correlation pair is reused later
- **WHEN** one wait consumes an event and a later loop occurrence registers the same event/correlation pair
- **THEN** the next pending or later accepted event in durable acceptance order may satisfy the new wait and occurrence-specific matching belongs in `CorrelationId`

#### Scenario: Definition fanout is accepted
- **WHEN** a fanout route is accepted for one definition identity
- **THEN** the provider atomically snapshots all current nonterminal persisted instances for that `DefinitionId` across versions, independent of the accepting host's registered catalog or resident instances, persists one independently deduplicated delivery per target, excludes later instances, and treats an empty snapshot as accepted

#### Scenario: Start-or-deliver is accepted
- **WHEN** a route carries exact definition identity/version, start idempotency key, typed workflow input, and a distinct event payload
- **THEN** acceptance atomically creates or reuses a durable pending start intent bound to identity/version/normalized input and retains the event; a definition-owning host then atomically creates or reattaches the compatible instance, target inbox delivery, and continuation without inferring input from event payload

#### Scenario: Callback-only ingress accepts start-or-deliver
- **WHEN** a definition-less ingress host accepts a start-or-deliver route whose durable start binding is not already incompatible
- **THEN** it commits the pending start intent and event without loading a definition, and a later definition-owning pump materializes them without broker redelivery

#### Scenario: Accepted start intent cannot be resolved
- **WHEN** the pump proves a permanent semantic incompatibility from authoritative data, beyond a local reader or version absence
- **THEN** it records observable poison against the durably owned intent/event rather than losing it or changing the earlier acceptance result

### Requirement: Workflow and step deadlines survive restart
`CompleteWithin` SHALL persist one positive finite absolute deadline measured from instance start and include admission queueing, retries, delays, event waits, lease queueing, and every continue-as-new generation.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

When it wins, the owner SHALL elect and fence immediately, cancel waits and timers, signal attempts and suppress merges. Retain the decision through cleanup or quarantine. Only after disposition SHALL one terminal commit publish `TimedOut` with `WorkflowDeadlineExceededException`. `WithStepTimeout` SHALL persist/fence one business-step attempt deadline. Before first dispatch the runtime SHALL commit the `StepOperationId`, positive retry-policy `AttemptNumber`, optional absolute attempt deadline, and in-flight marker. Every physical dispatch SHALL mutate a fixed-codec-detached copy of the last committed state; only a winning successful transition commits it, while failed/timed-out/late copies are discarded. Host-loss, replay, expected-version conflict, and lost-response redispatch SHALL reuse the same operation ID, attempt ordinal, and deadline and SHALL NOT consume retry budget. Only a committed eligible failure/timeout transition SHALL increment the ordinal. The next deadline starts at dispatch admission. `maxAttempts = 1` SHALL permit redispatch of ordinal one but no policy retry. If no final election, due workflow deadline or accepted stop takes precedence and recovery finds an expired in-flight ordinal, it SHALL commit timeout without redispatch and either schedule the next ordinal when budget remains or terminalize. Outside a durable lease scope, a token-ignoring timed-out body MAY overlap a policy retry while retaining its physical throttle/transient capacity. Inside a durable lease scope, a later policy retry SHALL NOT start in the same process until the prior body has actually returned; after host loss, recovery MAY redispatch the same ordinal only on proof of return, process death or an effective resource fence, while the lease ambiguity and every durable ticket remain capacity-reserving. Runtime orchestration SHALL NOT delegate these semantics to Polly.

#### Scenario: Host restarts during a step attempt
- **WHEN** a timed step is in flight across host loss
- **THEN** recovery reuses the persisted operation ID, attempt ordinal, and deadline, fences a late prior result, and consumes no policy retry unless a timeout/failure transition commits

#### Scenario: In-flight deadline elapsed before recovery
- **WHEN** replay loads an in-flight attempt whose absolute deadline already passed with no higher priority decision
- **THEN** it commits timeout without redispatch and either schedules the next ordinal within budget or terminalizes when no policy retry remains

#### Scenario: Workflow deadline passes while waiting
- **WHEN** a durable instance remains parked at an event or resource wait beyond its workflow deadline
- **THEN** the runtime commits the workflow timeout decision without treating external protected work as proven stopped

#### Scenario: Retry eligibility is evaluated
- **WHEN** an authored failure, normalized exception, or `StepAttemptTimeoutException` occurs and attempt budget remains
- **THEN** the runtime retries after the fixed delay, while cancellation, workflow deadline, termination, definition conflict, and runtime invariant failures never retry

#### Scenario: Late body overlaps retry
- **WHEN** a token-ignoring timed-out body remains physically active after a retry starts
- **THEN** outside a durable lease scope it has no commit authority, mutates only its discarded copy, and retains physical throttle/transient capacity until return

#### Scenario: Leased timed-out body is still running
- **WHEN** a timed-out attempt inside an active durable lease scope ignores cancellation and remains physically active in the current process
- **THEN** the obligation becomes `AmbiguousHeld`, retains the same `StepOperationId`, protection token, tickets, and reserved capacity, and the next retry does not start until the prior body returns

#### Scenario: Leased attempt is recovered after host loss
- **WHEN** a host is lost with an in-flight leased attempt and process death is proven
- **THEN** recovery may redispatch the same ordinal with the same `StepOperationId`, deadline, and protection token because the prior process body is gone, while the obligation remains `AmbiguousHeld` until exact scope disposition

### Requirement: Step operation identity survives replay
The durable runtime SHALL provide one runtime-created `StepOperationId` for each logical business-step visit and persist or deterministically derive it from committed occurrence coordinates.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

It SHALL remain stable across policy retries, timeouts, crash redispatch, expected-version conflicts, and competing drivers and SHALL change across loop re-entry, branch/item occurrence, or continue-as-new generation. `AttemptNumber` SHALL identify the committed retry-policy ordinal and SHALL remain unchanged across physical redispatch of that ordinal.

#### Scenario: Create-or-observe call is ambiguous
- **WHEN** a durable step is redispatched after process loss during an external API call
- **THEN** the step receives the same operation ID and attempt ordinal so its application adapter can observe or deduplicate the same logical request without consuming retry budget

### Requirement: Durable leases are lexical occurrence-owned obligations
A scoped durable acquisition SHALL use one persistent runtime-generated obligation with the normative lifecycle `Queued -> PendingCommit -> Held -> ReviewMarked -> AmbiguousHeld -> Quarantined -> Released`, plus `CancelledBeforeGrant` and `LeaseLost` terminal side paths.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The obligation SHALL retain exact instance/generation/fiber/scope occurrence, protection token, tickets, pool/units, and provider-generation identity. `LeaseProtectionToken` SHALL be minted and committed with the queued obligation before capacity admission and delivered to author code only after grant. `Queued` and `CancelledBeforeGrant` reserve zero; `PendingCommit`, `Held`, `ReviewMarked`, `AmbiguousHeld`, and `Quarantined` reserve every exact ticket unit. Its entire non-empty duplicate-free `ResourceLeaseRequest` SHALL grant atomically. A dynamic request delegate SHALL be deterministic and side-effect-free, MAY be re-invoked before commit, and SHALL produce exactly one normalized committed request before provider mutation; replay SHALL reuse that request. Static and dynamic normalized requests SHALL validate all pool names before queue/operation/provider mutation and SHALL throw `ResourcePoolNotConfiguredException` with code `WF-RESOURCE-POOL-NOT-CONFIGURED` carrying every copied, distinct, ordinal-sorted missing name. If capacity is unavailable, only the requesting fiber SHALL park.

Grant and cancellation SHALL be serialized at durable commit boundaries. Cancellation that wins while still `Queued` SHALL commit `CancelledBeforeGrant` with zero tickets and zero reserved units. Once `GovernanceReservationCommitted` wins, cancellation SHALL NOT erase or forget tickets. Cancellation before `WorkflowActivationCommitted` SHALL perform one exact compensating release because author code was never admitted; cancellation after activation SHALL use normal proven lexical release or ambiguity-preserving quarantine. Delayed or duplicated commands after a winner SHALL be idempotent stale no-ops.

Normal lexical body completion and causally proven pre-effect/cleaned-up failure SHALL release exact tickets before parent resume. A retryable step timeout, ambiguous submit, or recovered in-flight attempt while the lexical owner remains recoverable SHALL move `Held` or `ReviewMarked` to `AmbiguousHeld`, not detach the lease or make it confirmable. Every retry SHALL retain the same `StepOperationId`, `LeaseProtectionToken`, exact tickets, and reserved capacity. A successful retry SHALL NOT by itself erase the earlier ambiguity. If the scope later attempts to exit while ambiguity remains, or retry exhaustion, cancellation, workflow deadline, forced termination, or owner abandonment wins, one atomic transition SHALL detach the obligation as `Quarantined` before branch/item failure, merge, parent continuation, or terminal progression. For a `WhenAllOutcomes` branch/item, quarantine transfer and failed outcome SHALL commit before parent merge/progression; the merge SHALL NOT release or reuse the ticket. Only trusted causal stop confirmation or an end-to-end protected-resource fence MAY move `Quarantined` to `Released`. Elapsed time, terminal workflow state, metadata deletion, a successful retry alone, or holder liveness guess SHALL NOT release it.

Each exact ticket SHALL use its pool-owned review timestamp, so tickets in one atomic mixed-pool request MAY become due independently. A due ticket SHALL be marked/audited without splitting ownership or granting from its units. Reconciliation SHALL release only from causal proof that the acquisition never committed, already released, or belongs to a terminal owner with cleanup and protected-work stop/fence proven. A missing expected ticket for an active owner SHALL produce `LeaseLost` and SHALL NOT silently reacquire.

Downward resize MAY create `max(0, reserved - configured)` debt, SHALL revoke nothing, and SHALL block new grants until debt is zero and the whole next request fits.

#### Scenario: Owning branch completes normally
- **WHEN** a leased branch body reaches its lexical end with no ambiguous protected work
- **THEN** exact obligation/ticket release commits before parent join or resume

#### Scenario: Cancellation wins before reservation
- **WHEN** cancellation commits while a lease obligation is still `Queued`
- **THEN** it becomes `CancelledBeforeGrant` with no ticket, no reserved capacity, and every delayed grant command is a stale no-op

#### Scenario: Reservation wins before cancellation
- **WHEN** governance reservation commits before cancellation
- **THEN** cancellation preserves the exact tickets and either compensates before workflow activation or follows proven release/quarantine after activation

#### Scenario: Retry succeeds after a leased timeout
- **WHEN** a later attempt with the same operation ID succeeds after the lease entered `AmbiguousHeld`
- **THEN** the successful step transition does not silently restore `Held` or release capacity, and an ambiguous lexical exit transfers the exact obligation to `Quarantined` before progression

#### Scenario: Leased retries are exhausted
- **WHEN** the final eligible attempt fails while the obligation is `AmbiguousHeld`
- **THEN** quarantine transfer commits with the exact token/tickets before scope failure, merge, parent continuation, or terminal progression becomes visible

#### Scenario: Descendant attempts acquisition under an ancestor
- **WHEN** a stale plan attempts descendant acquisition while an ancestor obligation is pending or held
- **THEN** runtime defense commits deterministic terminal instance failure with `SFE-RUN-002` before queue or pool mutation, suppresses merges, and does not park, retry after restart, or report an input-delivery `Poisoned` outcome

#### Scenario: Review deadline passes for a live owner
- **WHEN** a pool review timestamp passes while committed owner state remains active or reconstructable
- **THEN** the obligation is marked/audited and capacity remains reserved without holder renewal

#### Scenario: Mixed-pool tickets reach different review deadlines
- **WHEN** one atomic request holds tickets from pools with different review policies
- **THEN** each exact ticket is marked/reconciled at its own pool-owned deadline while the whole obligation and every unresolved unit remain capacity-reserving

#### Scenario: Reconciliation proves a release gap
- **WHEN** exact owner/provider evidence proves the acquisition never committed, already released, or belongs to a terminal cleaned-up owner whose protected work is stopped/fenced
- **THEN** compare-and-act records one recovered release against the matching obligation, tickets, and provider generations

#### Scenario: Expected provider ticket is missing
- **WHEN** committed owner state remains active but an expected exact ticket/provider generation is absent
- **THEN** the owner receives `LeaseLost` and cannot continue or silently reacquire

#### Scenario: Forced termination has not stopped protected work
- **WHEN** an instance is terminal but causal evidence does not prove protected work stopped or fenced
- **THEN** its exact obligation remains quarantined and no waiter receives those units

#### Scenario: Trusted stop confirmation arrives
- **WHEN** a trusted reconciler calls `IDurableResourceLeaseRecovery.ConfirmProtectedWorkStoppedAsync` for the exact `LeaseProtectionToken` using an idempotent `StopConfirmationId`
- **THEN** runtime compare-and-act releases only that matching quarantined obligation once

#### Scenario: Release immediately grants a waiter
- **WHEN** exact release transfers freed units directly to an eligible queued request
- **THEN** ticket and unit conservation remain exact even though global available capacity does not return to an earlier snapshot

#### Scenario: Pool shrinks below reservations
- **WHEN** configured capacity falls below current reserved units
- **THEN** no reservation is revoked, debt is visible, and no new grant occurs until release or upward resize clears debt and the next request fits

#### Scenario: Stop confirmation is serialized with release
- **WHEN** confirmation is evaluated against confirmation-ID binding, prior accepted confirmation, live lexical ownership, quarantine eligibility, and missing/normally released state
- **THEN** precedence is `ConfirmationConflict`, `AlreadyConfirmed`, `NotConfirmable`, `Released`, then `TokenNotFound`, and capacity releases at most once

### Requirement: Durable resource governance is one serialized provider aggregate
V1 SHALL maintain one resource-governance aggregate per configured `ResourceGovernancePartitionId`.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The aggregate SHALL own every immutable pool creation definition, FIFO queued atomic multi-pool request, reservation/ticket, review mark, idempotent resize operation, confirmation binding, and tombstone in that partition. `DurableResourcePoolDefinition.Capacity` SHALL be immutable creation capacity, while `DurableResourcePoolSnapshot.ConfiguredCapacity` SHALL be current capacity after committed resizes. Startup SHALL atomically create definitions; later hosts SHALL present identical creation name/capacity/review values or fail even when current capacity differs, and startup SHALL NOT reset current capacity or resize debt. `ReviewAfter` SHALL mark for reconciliation only. `GetAsync` and `ResizeAsync` SHALL throw `ResourcePoolNotConfiguredException` for an unknown pool before mutation. `ResizeAsync` SHALL reject capacity less than one with `ArgumentOutOfRangeException` before operation-ID binding or aggregate mutation; otherwise it SHALL be idempotent by `ResourcePoolOperationId` and expose no force-release path. When `ResizeAsync` returns normally, its outcome SHALL be the closed `DurableResourcePoolResizeResult.Applied` or `.Conflict` variant. Exact replay of one operation ID/pool/capacity tuple with a stored response SHALL return the originally recorded `Applied`. For a legacy binding genuinely missing that response, the engine SHALL return its historical `Applied` only when the validated latest full state is the poststate of that same operation and proves its original response; otherwise it SHALL throw `InvalidOperationException` reporting the unavailable original response without append or mutation, as specified by the canonical management-and-querying contract and MG-064. Known reuse with another pool or capacity SHALL return `Conflict` containing recorded and attempted mutation facts and SHALL perform no mutation. Current reads and fresh operation IDs SHALL remain available under the ordinary validation rules.

The engine SHALL use `IDurableResourceGovernanceStore.LoadLatestAsync(partitionId, cancellationToken)` for partition initialization, current-state reads, mutations and conflict retries. The provider SHALL return one committed view of the requested partition, its authoritative version and its latest record. `ResourceGovernanceHead.Create(partitionId, version, record)` SHALL require a non-null partition, a nonnegative version, no record at zero and one record at a positive version with matching sequence. The engine SHALL reject a head for another partition. It SHALL decode only the selected v1 `state-committed` full state and validate its current ownership and accounting before serving it or appending at the returned version. A damaged selected record or a missing/mismatched latest record relative to the available head version SHALL fail closed. Recovery SHALL NOT fall back to an older record. Only a version-zero head may initialize a partition; an invalid empty state at a positive version SHALL fail without appending creation facts. A read SHALL return detached record bytes; the v1 state envelope remains readable.

Experimental SQL Server SHALL store a per-partition version on new writes. Only a legacy partition document with an absent version property MAY use its record count as the available head. Its latest sequence, format, checksum and state SHALL still be validated. A present null, non-integral, negative or mismatched version SHALL be rejected. A coherent suffix removal from a legacy document can be indistinguishable from a legitimately shorter legacy partition. No provider can identify replacement by an older internally consistent whole document using that document alone. Reading a legacy document SHALL NOT save or migrate it.

Explicit full-history inspection SHALL continue through `LoadAsync`. `ResourceGovernanceRecord.FromPersisted` SHALL validate one positive sequence, supported protocol format, checksum, and a defensive payload-byte copy. `ResourceGovernanceStream.Create(long version, IReadOnlyList<ResourceGovernanceRecord> records)` SHALL reject a negative version, null collection, null entry, gap, duplicate, reordering, or version mismatch; defensively copy the collection; require version zero exactly when empty; and require the complete v1 history sequence `1..Version`. `AppendAsync` SHALL reject/certify an empty or nonconsecutive batch, defensively copy it, require sequence `expectedVersion + 1` through `expectedVersion + count`, and commit the whole ordered batch or return expected-version `Conflict` without a partial append.

The runtime SHALL expose exactly four internal post-commit certification barriers, never application or provider-storage API: `WorkflowPendingObligationCommitted`, `GovernanceReservationCommitted`, `WorkflowActivationCommitted`, and `GovernanceOwnershipConfirmed`. Their enum/fact/gate types SHALL remain internal in `OrcaCore.Engine.Durable.ResourceGovernance`; `OrcaCore.ProviderCertification` SHALL consume them through the Engine.Durable test friend edge. Its separate Provider.Abstractions grant is limited to instance ownership and claim certification. Each barrier fact SHALL be immutable and carry partition, lease obligation, instance, generation, fiber occurrence, scope-entry occurrence, protection token, workflow and governance stream versions, plus the exact ticket ID, pool, units, and provider generation for every ticket then known. The barrier SHALL signal and block after the named durable commit and before the next protocol command so the deterministic certification fixture can stop the host at that boundary. Re-entry MAY report the same occurrence/barrier again but SHALL preserve equal facts and SHALL NOT create a new obligation or ticket.

#### Scenario: Atomic request crosses pools
- **WHEN** one request needs multiple pools in the configured partition
- **THEN** one expected-version governance transition grants every requirement or none and preserves fixed FIFO committed-request order

#### Scenario: Workflow/governance handoff crashes
- **WHEN** certification stops a host at any one of the four named post-commit barriers
- **THEN** recovery completes or compensates the exact occurrence while all uncertain tickets remain reserved and workflow/governance ownership agrees on obligation, instance, generation, fiber, scope entry, token, ticket, pool, units, and provider generation

#### Scenario: Provider persists governance
- **WHEN** a durable provider implements `IDurableResourceGovernanceStore`
- **THEN** `LoadLatestAsync` returns the head for ordinary recovery, explicit `LoadAsync` creates one defensively copied full stream through `ResourceGovernanceStream.Create`, and expected-version ordered-batch `AppendAsync` preserves per-record checksum/format validation, exact sequence continuity, all-or-conflict append, and no partial batch

#### Scenario: Persisted governance stream is malformed
- **WHEN** a provider returns a null/mutable record collection, version mismatch, sequence gap, duplicate, reordering, unsupported format, bad checksum, or payload later mutated by its source buffer
- **THEN** explicit history validation rejects the malformed stream or the accepted detached record remains unchanged by source mutation

#### Scenario: Resize operation ID is reused with changed intent
- **WHEN** one `ResourcePoolOperationId` was recorded for a pool/capacity and is submitted with another pool or capacity
- **THEN** `ResizeAsync` returns `DurableResourcePoolResizeResult.Conflict` with recorded and attempted facts, changes no pool state, and grants no waiter

#### Scenario: Host restarts after a persisted resize
- **WHEN** a pool was created at capacity N, resized to current capacity M with possible debt, and a later host supplies the original creation definition N
- **THEN** startup succeeds and retains M and debt; supplying M or any other value as creation capacity fails even when it equals current capacity

#### Scenario: Pool management input is invalid
- **WHEN** `GetAsync`/`ResizeAsync` names an unconfigured pool or `ResizeAsync` receives zero or negative capacity
- **THEN** the typed unknown-pool or range exception occurs before operation-ID binding, aggregate mutation, queue change, or provider append

#### Scenario: Provider only has per-workflow streams
- **WHEN** a provider cannot serialize the configured cross-workflow pool partition
- **THEN** startup/certification rejects it as incapable of v1 durable leasing

#### Scenario: Recover the current partition state
- **WHEN** a nonempty partition is reopened or a pending command retries after an append conflict
- **THEN** the engine reloads the authoritative head, restores its complete current state including retained identity bindings and bases its next append on that head's version

#### Scenario: Latest record cannot establish current ownership
- **WHEN** the head has the wrong partition, a positive version lacks its record, the latest sequence disagrees with the head, or the selected record has an invalid format, checksum, state envelope or current accounting
- **THEN** initialization or the current operation fails before returning state, granting tickets, appending a transition or treating the partition as empty

### Requirement: Durable DAG progression is runtime owned
The durable DAG runtime SHALL reconstruct node readiness from committed DAG state, evaluate each opaque `MapInput` only after all declared direct dependencies succeed, commit each fixed-codec node input once from immutable run input plus successful direct dependency outputs, start or reattach one durable child workflow instance per node occurrence, and continue after child outcomes without caller-owned ready/completed sets.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

`Build` SHALL reject only inspectable structural faults, including a missing or duplicate `MapInput`; it SHALL NOT claim to discover an undeclared/non-direct `OutputOf` call hidden in delegate code. Mapper access to an undeclared, non-direct, resultless, foreign-plan, or otherwise invalid output SHALL fail deterministically as `DAG_INPUT_MAPPING_INVALID` during mapping evaluation before node-input commit or child start. The node becomes failed, its dependants become dependency-blocked as applicable, and independent nodes remain valid and continue. The runtime SHALL support independent nodes whose mapper uses only immutable run input, resultless dependency-only nodes, and resultful output-bearing nodes. Every node/snapshot SHALL use zero-based authored order. `MaxConcurrentNodes` SHALL count every started nonterminal child node, including a child parked in a workflow wait, until that child becomes terminal. Child failed/timed-out/terminated SHALL map to stable `CHILD_FAILED`/`CHILD_TIMED_OUT`/`CHILD_TERMINATED`; child cancellation without a DAG-run cancellation request SHALL map to `CHILD_CANCELLED` failure. Without a run cancellation request, the run SHALL fail on any non-success child and succeed only when all nodes succeed.

The runtime SHALL create/reopen immutable graph/run input, discover/recover nonterminal runs, serialize all progression under a live fence/expected version, record mapping failure with transitive DependencyBlocked closure, join authoritative child terminal facts once, and cancel/terminalize without caller pumps. Ordinary declared-type decoding of ANY successful direct resultful output, including unused outputs, SHALL fail as DAG_INPUT_MAPPING_INVALID before mapper/input/start; protocol/storage failures SHALL retain runtime classifications. Child identity SHALL hash ONLY run GUID and ordinal by SHA-256 of UTF-8 orcacore-dag-child-v1\n<lowercase-D run GUID>\n<invariant ordinal>\n; its first 32 hex characters form Guid N (all-zero last digit becomes 1). Workflow/version/fingerprint/types/input bytes SHALL bind SEPARATELY on collision. The current fenced owner SHALL reapply its host-owned MaxConcurrentNodes per run after restart. StartAuthorized and all started nonterminal children, including parked children, SHALL retain admission until authoritative join. A full ceiling SHALL return CapacityDeferred with no input/start commit and wait for capacity/ownership notification; AdmissionStopped SHALL mean cancellation/terminal barrier only. Lower takeover limits SHALL NOT cancel/forget prior admissions. The six-call child result union SHALL add CapacityDeferred and delegate admission to this fenced coordinator, never become a second unfenced lane. Durable.Hosting SHALL define the internal ready sink; Dag.Hosting SHALL implement it/evaluate mappers, with no reverse edge, codec access or new friend. Public run terminal waits SHALL share or register an addressed notification and recheck without polling. Internal child observers SHALL retain the local commit signal and use bounded shared authoritative run rechecks only when provider observer capacity denies admission or renewal. The fallback SHALL preserve exact child and run authority and SHALL NOT apply to public terminal waits. Integrity faults SHALL stop admission visibly without claiming physical work stopped; only authoritative reconciliation SHALL release uncertain slots.

Dag.Hosting SHALL own the admission/mapping coordinator; Durable.Hosting SHALL own the lease broker and every-host join/cancellation coordinator, using the same provider FIFO. Dag.Hosting SHALL obtain/release/renew its turn only through the exact internal run bridge, never call a provider port or dispatch admission to a remote coordinator. Each granted admission turn SHALL apply its local host-owned ceiling; successive hosts may use different ceilings but SHALL NOT admit concurrently. A granted turn SHALL release after at most one atomic mutation and before every idle/capacity/child wait. Renewal SHALL NOT extend its absolute 15-second deadline; stale append SHALL be rejected; all eager decode, mapper evaluation and normalization SHALL occur outside any turn with no mapper time budget. Physical evaluations SHALL use distinct internal DagEvaluationParallelismPerRun=1 isolated run lanes, NEVER a host-global MaxConcurrentNodes pool. Lightweight dispatch SHALL be round-robin without waiting on other run mappers; a stuck/cancelled mapper SHALL retain only its own dedicated lane until return, with no overlapping replacement. Completed immutable results SHALL survive unrelated version conflicts/capacity deferral and commit under a fresh short turn after binding/readiness/barrier/capacity recheck. New admission requests SHALL NOT overtake earlier joins/cancellation; under healthy storage/scheduling, K prior live turns bound progress by (K+1)*15 seconds plus bounded service delays, with at most 30 seconds per dead waiter. The captured-turn child bridge SHALL NOT borrow a newer fence. Public cancellation SHALL originate through DagRunHandle on a DAG-role host; every durable host SHALL consume committed child-cancellation/join work. Same-host purposes SHALL use one arrival FIFO before provider FIFO, with OwnerBusy/LocalQueueFull explicit outcomes. OpenChildBridgeForTurn SHALL capture the sole explicit validated host-limit argument. Persisted nodes SHALL use StartAuthorized, not Running, and project it as public Running with logical admission StartedAt.

MaxConcurrentNodes SHALL remain solely the host-owned PER-RUN ceiling on admitted nonterminal child/start intents. Evaluation SHALL select only the lowest Ready authored ordinal within F=max(0,current local ceiling-admitted children) and SHALL start none at F=0. There SHALL be zero look-ahead and at most one evaluation OR retained receipt plus one coalesced admission request per run/host. Successful admission of n SHALL recheck under the fence F>0, lower Ready count<F and lower Ready count=0; otherwise CapacityDeferred SHALL commit no input/start. Mapping failure SHALL need no child slot. A newly Ready lower ordinal SHALL invalidate one higher speculative receipt to preserve single-host progress, but elapsed time, unrelated version conflict and full capacity SHALL NOT cause reevaluation. Cross-host duplicate evaluation SHALL be explicit and bounded one/run/boot host, not exactly-once mapper invocation. Non-success child joins SHALL transitively block every reachable Pending/Ready descendant in the same append; success alone readies eligible dependants. Unaddressed ready hints SHALL acknowledge validated/coalesced local wake acceptance before evaluation, hold no claim across mapping and recover acknowledged/lost/poisoned hints through continuous wrapping nonterminal-run discovery with at most five seconds between full passes. DG-P22–24 SHALL certify authored ties on one/two hosts, cross-run slow/stuck isolation and bounded receipts, and ready-hint/host-death recovery on real production storage.

#### Scenario: Host restarts during a DAG run
- **WHEN** a DAG resumes after one node child was started before host failure
- **THEN** runtime reconstruction reattaches the deterministic child identity and does not duplicate the node occurrence

#### Scenario: Required dependency fails
- **WHEN** one node's required dependency reaches failure
- **THEN** its input mapping is not invoked, it and its dependant chain become dependency-blocked as applicable, and independent ready/running nodes continue until no node can progress

#### Scenario: Opaque mapper reads an undeclared output
- **WHEN** `MapInput` calls `OutputOf` for an undeclared or non-direct dependency
- **THEN** mapping evaluation fails with `DAG_INPUT_MAPPING_INVALID` before input commit or child start, the node fails deterministically, its dependants block, and independent nodes continue

#### Scenario: Independent node maps only run input
- **WHEN** a node declares no dependencies and its one mapper uses only immutable DAG run input
- **THEN** `Build` accepts the structurally complete node and runtime mapping may commit its input and start it normally

#### Scenario: Started child is parked
- **WHEN** a started child workflow is nonterminal but parked in a wait
- **THEN** it continues to consume one `MaxConcurrentNodes` admission until terminal and another eligible node remains unadmitted when the cap is full

#### Scenario: DAG run terminalizes after mixed outcomes
- **WHEN** no node can progress after successes, failures, cancellations, and dependency blocking
- **THEN** the terminal result lists every node once in stable node order with its final succeeded, failed, cancelled, or dependency-blocked status

#### Scenario: DAG run cancellation is requested
- **WHEN** a caller requests cancellation through `DagRunHandle`
- **THEN** new admission stops, pending/ready nodes become cancelled, running nodes become cancellation-requested and propagate to children, dependency-blocked nodes remain blocked, and the run becomes cancelled only after running children are terminal

#### Scenario: DAG hosting starts a child
- **WHEN** `OrcaCore.Dag.Hosting` progresses a ready node
- **THEN** it uses the named versioned internal child-start/join bridge exposed only by `OrcaCore.Durable.Hosting` through the single friend declaration, with no public child member

#### Scenario: Remote join releases admission during slow out-of-turn mapping
- **WHEN** a different durable host queues an authoritative child join while slow mapping runs outside ownership
- **THEN** the owner releases or expires within its hard deadline and FIFO grants the join without being overtaken by new admissions

#### Scenario: Another DAG host requests cancellation
- **WHEN** another DAG-role host uses its public DagRunHandle while a mapper evaluates outside any turn
- **THEN** the fair cancellation turn commits the admission barrier and all late stale mapping results are rejected

#### Scenario: Full ceiling is capacity-deferred rather than stopped
- **WHEN** an eligible node encounters a full host-owned window including parked and StartAuthorized children
- **THEN** no mapped input/start commits and the turn releases before a capacity notification wait, returning CapacityDeferred not AdmissionStopped

#### Scenario: Unused declared output cannot skip decode validation
- **WHEN** an unused successful direct resultful dependency cannot decode as its declared type
- **THEN** DAG_INPUT_MAPPING_INVALID is recorded before mapper/input/start and descendants block while independent branches continue

#### Scenario: Successful null input is present bytes
- **WHEN** a legal nullable mapper returns null
- **THEN** the bridge persists input presence plus the four UTF-8 null bytes and committed-byte fingerprint


#### Scenario: Slow valid mapper still commits
- **WHEN** valid mapping takes longer than fifteen seconds and unrelated joins change the run version
- **THEN** one in-flight evaluation completes, its immutable result survives the unrelated changes and capacity deferral, and one short fenced commit admits it without rerunning the mapper

#### Scenario: Slow mapper cannot reorder a one-slot ready tie
- **WHEN** lower and higher authored nodes are Ready with one free child slot and the lower mapper is slow on competing hosts
- **THEN** only the lower ordinal may commit and the higher waits without wall-clock admission priority

#### Scenario: Cancelled stuck mapper does not exhaust another run
- **WHEN** one run retains a nonterminating evaluation after cancellation and another healthy run is Ready on the same host
- **THEN** the healthy run dispatches through its independent run lane while the stuck mapper retains only its own thread

#### Scenario: Acknowledged ready wake survives host death during evaluation
- **WHEN** a host acknowledges a validated ready wake and dies before mapped-input commit
- **THEN** another DAG host discovers the authoritative Ready node even without a surviving hint and evaluates it without polling a terminal waiter

### Requirement: Pending inbox matching is atomic and ordered
Direct-target inboxes and route-level correlation inboxes SHALL retain accepted unmatched envelopes in durable acceptance order.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Wait registration, event acceptance, claim, timer competition, and event consumption SHALL use the same serialized mutation boundary needed to prevent both loss and double consumption. A successful consuming workflow transition SHALL atomically mark the inbox event applied; a failed/conflicted transition or host crash before that commit SHALL leave it re-matchable. Wait cancellation, timeout, scope cleanup, or instance eviction SHALL NOT silently delete an unmatched accepted event. Terminal or semantically unresolvable records SHALL become observable poison/dead-letter state.

#### Scenario: Event and wait registration race
- **WHEN** one host accepts an event while another commits the matching wait
- **THEN** exactly one atomic order wins, leaving either one claimed event and runnable owner or one pending event plus registered wait, never a lost or doubly consumed envelope

#### Scenario: Host fails while applying a claimed event
- **WHEN** a host crashes after claim but before the consuming workflow transition commits
- **THEN** recovery can reclaim the same event and apply it once logically using the unchanged event identity

### Requirement: Durable publish uses the transactional outbox
Every durable authored `Publish` SHALL create a complete `WorkflowOutboundEvent` with stable event contract name/version, replay-stable `EventId`, correlation, optional inbound causation `EventId`, origin instance/definition/version, deterministic UTC occurrence time, and fixed-codec payload.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Workflow progression and the external outbox record SHALL commit atomically. The external outbox pump SHALL invoke only application `IWorkflowEventDispatcher.DispatchAsync(WorkflowOutboundEvent, CancellationToken)`, SHALL never forward internal continuation records or provider `OutboxWrite`, and SHALL preserve the same event identity across at-least-once retries. `WorkflowEventDispatchResult.Succeeded` SHALL mark dispatched, `RetryableFailure(WorkflowEventDispatchFailure)` or non-cancellation adapter exception SHALL retain retryability only below the persisted limit, cancellation SHALL release the claim, and `PermanentFailure(WorkflowEventDispatchFailure)` SHALL record observable poison state carrying the immutable stable-code/optional-detail failure.

#### Scenario: Host crashes around publish commit
- **WHEN** a host fails before or after the atomic workflow/outbox commit
- **THEN** recovery observes either neither transition nor record, or both, and never a committed workflow transition with a missing outbound event

#### Scenario: Broker send succeeds before dispatch acknowledgement
- **WHEN** the process fails after the application dispatcher sends but before OrcaCore marks the record dispatched
- **THEN** a later attempt may resend the same outbound `EventId`, preserving the at-least-once contract for downstream deduplication

For external workflow-event records the provider SHALL pin a finite positive failure limit at publication, count each durably settled retryable result or non-cancellation adapter exception once per exact attempt and poison at the limit. Manual and automatic pumps SHALL share the counter across restart. Claims, contention, deferral, cancellation and uncertain provider commits alone SHALL NOT spend the budget. Preserve uncertainty for possibly entered sends. Only a new authorized generation starts a fresh counter.

#### Scenario: Retry threshold after restart
- **WHEN** a publication with limit two records one retryable failure, changes hosts, then records an adapter exception on another attempt
- **THEN** the second recorded failure opens one dead letter and stops automatic retry. A repeated settlement or abandoned claim cannot increment the counter again

### Requirement: Coherent execution loads bind versioned checkpoint positions
Every committed change of the durable execution envelope SHALL advance the workflow stream's optimistic concurrency version.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Yield and fiber-failure transitions SHALL include a `WorkflowExecutionPositionChangedEvent` in the same atomic batch as their checkpoint, including when no other workflow fact is emitted. The driver SHALL use the same captured checkpoint for its envelope and aggregate reconstruction and SHALL read its ordered complete tail from that checkpoint version. It SHALL NOT update only the expected stream version while retaining an unreconciled execution position.

The driver SHALL classify the entire tail before resuming. Facts that change position without sufficient reconstruction information SHALL cause a fresh checkpoint load; terminal, cancellation, park and retry state SHALL govern whether execution proceeds. Changing contention SHALL have bounded retries and preserve retryable continuation ownership. Repeated identical checkpoint bytes/version and ordered immutable tail identities at the same stream version SHALL quarantine unreconciled work with an offending-event diagnostic. A conflicted quarantine append SHALL reload rather than report a successful park. Quarantine SHALL NOT rewrite the checkpoint. No supported checkpoint repair exists; explicit rearm of unchanged bad state SHALL quarantine it again. This SHALL be diagnosed as an engine or provider integrity defect.

#### Scenario: Two hosts retain the same position version
- **WHEN** one host commits a position-only yield or fiber failure and another host attempts to commit using the old version
- **THEN** the first commit advances the version and the second is rejected without overwriting the winning checkpoint

#### Scenario: Another host advances between reads
- **WHEN** a competing host changes position between the checkpoint and tail reads, or commits after the tail read
- **THEN** the driver reloads the complete position or loses expected-version append without publishing the old logical effect again

#### Scenario: An unreconciled position remains unchanged
- **WHEN** consecutive reloads return the same unreconciled checkpoint and tail
- **THEN** the driver quarantines with the offending event type, preserves the checkpoint and bad tail, and rearming the unchanged instance causes quarantine again

#### Scenario: A concurrent cancellation wins the quarantine race
- **WHEN** cancellation commits before the expected-version quarantine append
- **THEN** the stale park is rejected and the driver reloads and honors cancellation before attempting to execute the unreconciled position

### Requirement: Scoped grant admission is conditional on the owning workflow checkpoint

Providers admitting scoped durable resource grants SHALL implement `ICheckpointGuardedResourceGovernanceStore.AppendIfCurrentAsync`.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

New grants, queue entries and FIFO promotions SHALL validate the checkpoint versions used to admit their owners in the same transaction as the expected-version governance append. Checkpoint validation and the governance append SHALL serialize with concurrent updates to those checkpoints. A provider decorator serving these operations SHALL preserve the same atomic check. A host whose provider lacks this capability SHALL fail before appending a governance batch that creates a scoped queue entry, grants a new scoped reservation, or promotes a scoped waiter.

#### Scenario: Cancellation commits after a worker reads eligibility

- **WHEN** an acquire or FIFO promotion reads a live owner checkpoint and the workflow commits cancellation before the governance write
- **THEN** the stale operation cannot grant a ticket to the cancelled occurrence or enter its protected work

#### Scenario: The guarded append conflicts

- **WHEN** the governance version differs or a required owner checkpoint is missing or has changed
- **THEN** the provider returns a conflict with the actual governance version and persists none of the batch

#### Scenario: No owner checkpoints are required

- **WHEN** the checkpoint condition set is empty and the governance version matches
- **THEN** the provider commits the ordered batch even before the first workflow checkpoint exists

#### Scenario: Two workers observe the same reservation

- **WHEN** both workers observe the same scoped ticket and one loses its workflow append
- **THEN** the losing worker leaves the original ticket and provider generation with the occurrence, before and after activation
- **AND** a replacement driving the still-pending occurrence can adopt that reservation

#### Scenario: Recovery replays closure before activation

- **WHEN** an occurrence closes before activation and governance has already recorded its receipt
- **THEN** recovery publishes one matching workflow release with the exact reserved tickets, or zero tickets when cancellation won before reservation
- **AND** replay preserves any successor ticket already transferred to a queued rival

### Requirement: Capacity increases grant the eligible partition FIFO prefix

A management resize that increases current capacity SHALL apply the capacity and reserve tickets for every eligible request in the grantable FIFO prefix in the same governance commit.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The first live request whose complete requirements cannot fit SHALL block younger requests, including requests for a different pool. A promoted scoped owner SHALL still satisfy its workflow checkpoint admission fence at commit. On conflict the operation SHALL reread current state and recompute its grants. Replaying a committed operation SHALL create no additional tickets or generations.

#### Scenario: Capacity increases while all pools are idle

- **GIVEN** A waits for two units of capacity-one pool X and B subsequently waits for one unit of idle pool Y in the same partition
- **WHEN** management raises X to two
- **THEN** both receive their tickets in the resize commit and no holder release is required

#### Scenario: Owner closes or a release wins during resize

- **WHEN** a resize races owner closure or a competing holder release
- **THEN** committed grants respect the winning governance version and scope checkpoints, preserve live FIFO order, and allocate each ticket exactly once

### Requirement: Deadline election binds the current owner and dispatch
`CompleteWithin` SHALL persist one positive finite absolute deadline measured from instance start and include admission queueing, retries, delays, event waits, lease queueing, and every continue-as-new generation.

#### Scenario: Contract checks across all cases
- **WHEN** validating durable execution and recovery against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

When the workflow deadline wins, the owner SHALL fence admission, cancel runtime waits and timers, signal active attempts, suppress merges and commit the exact cleanup or quarantine disposition. One terminal commit SHALL publish `TimedOut` with `WorkflowDeadlineExceededException` after that disposition. A pending disposition SHALL survive restart and retain the winning outcome. A due deadline SHALL win before a late success even if the wake is delayed.

`WithStepTimeout` SHALL persist and fence one business-step attempt deadline. Only a committed eligible failure or timeout with budget remaining SHALL advance the ordinal. Backoff persists the next ordinal and eligibility. A fresh deadline SHALL be created at dispatch admission after capacity is available. Before first dispatch the runtime SHALL commit the `StepOperationId`, positive retry-policy `AttemptNumber`, optional absolute attempt deadline, unique physical dispatch identity and in-flight marker. Every physical dispatch SHALL mutate a fixed-codec-detached copy of the last committed state. Only a winning successful transition commits it. Failed, timed-out and late copies SHALL be discarded.

Host loss, replay, expected-version conflict and lost responses SHALL preserve the operation ID, ordinal and existing deadline. If an outcome is uncertain, the owner SHALL reconcile the journal first. Permitted redispatch SHALL use a fresh physical identity without consuming policy retry budget. `maxAttempts = 1` permits redispatch of ordinal one but no policy retry. In the absence of an elected final decision, a due workflow deadline or an accepted stop, recovery of an expired in-flight ordinal SHALL commit timeout without redispatch and schedule an eligible retry or exhaust the budget. Outside a durable lease scope, a token-ignoring timed-out body MAY overlap a retry while retaining its physical throttle or transient capacity.

Within a durable lease, successor attempts SHALL wait for actual local predecessor return. Remote recovery SHALL require trusted proof of the prior invocation's return, process death or an end-to-end fence preventing stale protected action. A lost lock or expired grant SHALL NOT count as proof. Preserve `AmbiguousHeld`, exact protection token, tickets, generations and reserved units while the scope remains recoverable. Runtime orchestration SHALL NOT delegate these semantics to Polly.

#### Scenario: Host restarts during a step attempt
- **WHEN** a timed step is in flight across host loss
- **THEN** recovery reuses the persisted operation ID, attempt ordinal, and deadline, fences a late prior result, and consumes no policy retry unless a timeout/failure transition commits

#### Scenario: In-flight deadline elapsed before recovery
- **WHEN** replay loads an in-flight attempt whose absolute deadline already passed and no higher priority decision applies
- **THEN** it commits timeout without redispatch and either schedules the next ordinal within budget or terminalizes when no policy retry remains

#### Scenario: Workflow deadline passes while waiting
- **WHEN** a durable instance remains parked at an event or resource wait beyond its workflow deadline
- **THEN** the runtime commits the workflow timeout decision without treating external protected work as proven stopped

#### Scenario: Retry eligibility is evaluated
- **WHEN** an authored failure, normalized exception, or `StepAttemptTimeoutException` occurs and attempt budget remains
- **THEN** the runtime retries after the fixed delay, while cancellation, workflow deadline, termination, definition conflict, and runtime invariant failures never retry

#### Scenario: Late body overlaps retry
- **WHEN** a token-ignoring timed-out body remains physically active after a retry starts
- **THEN** outside a durable lease scope it has no commit authority, mutates only its discarded copy, and retains physical throttle/transient capacity until return

#### Scenario: Leased timed-out body is still running
- **WHEN** a timed-out attempt inside an active durable lease scope ignores cancellation and remains physically active in the current process
- **THEN** the obligation becomes `AmbiguousHeld`, retains the same `StepOperationId`, protection token, tickets, and reserved capacity, and the next retry does not start until the prior body returns

#### Scenario: Leased attempt is recovered after host loss
- **WHEN** a host is lost with an in-flight leased attempt and its process death is proven
- **THEN** recovery may redispatch the same ordinal with the same `StepOperationId`, deadline, and protection token because the prior process body is gone, while the obligation remains `AmbiguousHeld` until exact scope disposition

#### Scenario: A grant expires during a network partition
- **WHEN** a new owner observes an uncertain protected dispatch without trusted stop or fencing proof
- **THEN** it SHALL NOT redispatch that protected body or reclaim capacity by time alone
- **AND** it SHALL keep deadline, stop, inspection and reconciliation work eligible without creating a busy retry loop

#### Scenario: A timer survives a rollover
- **WHEN** the only root signal is consumed at ContinueAsNew and no later event arrives
- **THEN** rollover SHALL preserve the instance deadline and its effective wake, retire the old generation's obligations and time out the idle successor without another event

### Requirement: Recovery always has a durable next action
A runnable commit SHALL include a durable successor signal. Suspension SHALL retain the exact subscription, timer or grant obligation. An in-flight attempt or pending disposition SHALL be independently discoverable after loss of its grant, even under a longer outstanding pump claim. A busy observation SHALL defer or coalesce a wake without consuming the last recovery path. A cold wait SHALL release execution authority after the suspension commit.

#### Scenario: Restoring an interrupted dispatch
- **WHEN** an owner considers redispatch
- **THEN** the owner SHALL restore a coherent checkpoint and tail, honor pending controls and deadlines, and reconcile ambiguous commits before admitting any redispatch.

#### Scenario: A suspended owner disappears
- **WHEN** a host crashes after recording an active wait, a due retry, a dispatched attempt or a cleanup intent but before signalling a peer
- **THEN** an eligible replacement SHALL discover that duty without another application submission and SHALL resume the same binding and generation without resetting its deadline

#### Scenario: Result versus bookkeeping
- **WHEN** a body returned a known result and an unrelated append changes the version before the outcome is accepted
- **THEN** the current owner SHALL reconcile the existing decision, revalidate the prepared result against its full coordinate and pending controls and never re-invoke the body solely to resolve that conflict
- **AND** a committed outcome with a lost acknowledgement SHALL be observed once without another business entry

### Requirement: Workflow ownership cannot release protected capacity by itself
A new owner SHALL reconcile any pending exact disposition before returning a branch or item, merging, progressing a parent or publishing a terminal notice. If workflow and governance writes are separate, the runtime SHALL persist a uniquely identified intent, condition the action on current authority and exact queue or ticket identity, and require the matching durable receipt.

#### Scenario: Uncertain protected exit
- **WHEN** a protected scope exits with uncertain disposition or uncertain external submission
- **THEN** an uncertain protected exit SHALL transfer to capacity-reserving quarantine
- **AND** elapsed time, owner expiry, successful retry or body return alone SHALL NOT resolve uncertain external submission.

#### Scenario: Queued withdrawal races grant
- **WHEN** a workflow stops while its multi-pool request is transitioning from queued to granted
- **THEN** it SHALL cancel exact queued demand or reconcile the complete winning ticket group before publishing, releasing only causally definite work and quarantining uncertain work

#### Scenario: Release commits before publication and the owner dies
- **WHEN** a definite failure was recorded, governance committed the release and a new worker takes over before terminal publication
- **THEN** that worker SHALL verify the exact receipt, preserve the original failure and publish once without releasing a successor's tickets or repeating the body

### Requirement: Cold resource reservations check all affected workflows
A release or trusted resize MAY reserve a complete ticket group for a cold waiter without its execution grant. Governance SHALL serialize every affected authority in canonical order, validate the partition revision, full affected FIFO prefix, exact occurrence and pools, checkpoint, control revision, pending intents, disposition and deadline, and persist the reservation and recovery wake atomically.

#### Scenario: Reservation conflict and activation
- **WHEN** a provider attempts a reservation or a worker activates one
- **THEN** changed dependencies SHALL restart the transaction
- **AND** reservation SHALL NOT authorize a body
- **AND** activation SHALL require the waiter's own live execution grant and fresh revalidation.

#### Scenario: Control arrives before cold promotion
- **WHEN** A releases or an operator resizes a pool after B's stop intent but before B's checkpoint changes, or B's deadline has elapsed
- **THEN** governance SHALL withhold B's reservation, preserve FIFO and wake B for disposition without entering a body

#### Scenario: Reservation wins before control
- **WHEN** the reservation commits first, a stop arrives before activation and the host crashes
- **THEN** the replacement SHALL discover and settle the complete group without entry, releasing proven unentered capacity or quarantining uncertainty

### Requirement: Compatible workers alone advance business execution
A Durable worker SHALL recheck its exact installed capabilities, store incarnation and live execution grant before business execution. Missing support on that worker alone SHALL leave accepted work available to an eligible peer without parking, poisoning, consuming the final wake or charging policy attempts. An unresolved start under the event routing outcomes requirement is permanently incompatible only with affirmative evidence independent of this worker's local inventory.

#### Scenario: A v1 worker polls a v2 start
- **WHEN** a callback has accepted v2 and a worker with v1 for the same ID encounters the pending start first
- **THEN** the original intent and event remain intact and a later v2 worker can materialize one compatible instance without broker redelivery

#### Scenario: All matching executors are offline
- **WHEN** a workflow deadline or cancellation becomes due during absence of the required version
- **THEN** control election, stale-owner fencing and independently authorized cleanup progress, and pending business work cannot bypass the elected control

### Requirement: Subscription ownership survives host loss
The store SHALL atomically bind global identity, frozen target set, optional reply obligation, delivery revisions and continuation work. It SHALL serialize membership with creation and termination, retain accepted work without automatic expiry, and protect one consumption per event and instance. Each match SHALL commit inbox progression, resume data, timeout dismissal and authoritative transition under the same fence. Failure before commit SHALL leave the delivery re-matchable.

#### Scenario: Crash and redelivery
- **WHEN** one recipient commits and another worker dies before its match commits
- **THEN** a replacement can consume only the outstanding copy, independently of the completed recipient and without recalculating membership

#### Scenario: Capacity or identity conflict
- **WHEN** the event would exceed the audience limit or a selected inbox is at capacity
- **THEN** global duplicate or conflict wins first, otherwise the specified limit rejection or retryable capacity error leaves no partial acceptance

### Requirement: Accepted delivery identity survives disposition
Durable admission SHALL assign a stable identifier to each independent delivery, including an unbound reply or start obligation. The store SHALL preserve its original event, route, order, known target, schema, one-time binding decisions, attempts and disposition independently of sibling deliveries. Cleanup SHALL retain the evidence required for inspection and deduplication. Ephemeral SHALL retain its existing bounded process-local receipt policy.

#### Scenario: Early reply and two subscribers
- **WHEN** one accepted event creates two shared copies and an unbound exclusive reply
- **THEN** each has its own stable identity and later binding the reply or settling one copy never rewrites either other identity

#### Scenario: Pre-Init fanout
- **WHEN** a selected target finishes Init after a crash
- **THEN** assigning its reserved delivery to the appropriate declaration or ordinary lane preserves the original delivery identity and ordering key

### Requirement: Protected retry classification survives a change of worker

Every eligible worker SHALL classify admission and effects from the same committed occurrence, provider time and controls. A local acknowledgement MAY defer work. Its presence or absence alone SHALL NOT classify an effect, prove non-entry or allow release. Only a committed retry decision SHALL advance the ordinal. Recovery of the same attempt SHALL preserve its ordinal and deadline.

#### Scenario: Binding evidence for a protected path

- **WHEN** a definition includes a protected path
- **THEN** Each protected path SHALL bind either engine evidence alone or an immutable trusted integration identity and version in the definition manifest.
- **AND** Declare whether successful completion can leave external work outstanding.
- **AND** Such a path SHALL require a trusted integration and validation inside the lease.

#### Scenario: Assessing failure and preserving uncertainty

- **WHEN** an owner classifies a protected occurrence
- **THEN** A clean failure SHALL require a fenced proof excluding entry, a pure structural failure that could have caused no new effect, or a verified pre-effect rejection or full cleanup from that integration.
- **AND** Preserve all earlier uncertainty.
- **AND** Each decision SHALL retain the evidence identity and cover the exact occurrence, operation, ordinal and physical dispatch where present.
- **AND** An unclassified step failure SHALL retain uncertainty even on the original worker.

#### Scenario: Clean retry migrates

- **GIVEN** the prior attempt returned with verified pre-effect failure or completed cleanup, no earlier protected effect in the occurrence remains unresolved and the fenced retry decision is committed
- **WHEN** the original or another eligible worker resumes a zero-backoff yield or a due timer after capacity is available
- **THEN** both placements SHALL preserve the same operation, protection token, complete ticket group, retry ordinal and prior certainty
- **AND** after clean success and normal scope exit the runtime SHALL release exactly once without operator confirmation.

#### Scenario: A later rollback covers only its own attempt

- **GIVEN** A loses an external acknowledgement, B verifies only its own rollback and C subsequently succeeds under authorized retry
- **WHEN** the owner classifies the entire occurrence at exit
- **THEN** it SHALL require trusted causal evidence bound to the exact operation and attempt for each claimed rollback, and SHALL quarantine the group while A remains unresolved
- **AND** an ordinary failure result, an error code or a physical return alone SHALL NOT classify an unverified external failure as clean.

#### Scenario: Identical failures carry different proof

- **WHEN** a protected step reports the same failure before any effect, after verified rollback, or after an external call loses its reply
- **THEN** only trusted proof covering that invocation and excluding every escaped effect SHALL permit a clean classification after entry
- **AND** a bare typed rejection, missing proof or a rollback scoped only to a database transaction with an independent send SHALL retain uncertainty
- **AND** a missing required worker capability SHALL defer business work without debit or loss of control eligibility.

#### Scenario: Recovery finds an incomplete admission

- **WHEN** the new owner reconciles an interrupted admission
- **THEN** only an authoritative committed position excluding any possible prior entry MAY establish non-entry
- **AND** a lost acknowledgement, an older format, a missing row or an expired owner SHALL NOT suffice
- **AND** recovery of a potentially dispatched in-flight attempt SHALL retain ambiguity and require exact return or trusted process death before physical replay of that operation.

#### Scenario: A remote body is paused behind a resource fence

- **WHEN** a protected invocation may still run remotely and an end-to-end resource fence excludes stale action
- **THEN** the fence MAY support trusted release of detached capacity but SHALL NOT alone authorize retry or redispatch of that operation
- **AND** if physical entry was possible the runtime SHALL require exact return or trusted process death as well as current eligibility before any replacement invocation.

#### Scenario: A successful submission outlives the step

- **WHEN** a protected submitter returns success or a dynamic wait with external work still outstanding
- **THEN** the runtime SHALL commit the verified accepted work and original operation, dispatch, token and work incarnation with the transition, independently of step policy, and retain them through suspension and restart
- **AND** ordinary release SHALL require trusted terminal validation of that same work inside the lease immediately on resume, with no earlier ambiguity or outstanding work
- **AND** cancellation, a throwing condition, an unproven terminal report or any exit before validation SHALL quarantine unresolved work on exit. Unknown submission outcome SHALL retain ambiguity. A pure wait alone SHALL create no external duty.

#### Scenario: The prior submission remains uncertain

- **WHEN** a submit may have escaped, a protected attempt times out or recovery finds unresolved execution
- **THEN** the owner SHALL retain the exact capacity in `AmbiguousHeld` while recoverable and SHALL prohibit overlapping protected invocation
- **AND** neither a physical return, a replacement owner, duplicate suppression nor a successful retry alone SHALL erase that uncertainty
- **AND** on exit the obligation SHALL transfer to capacity-reserving quarantine before progression.

### Requirement: Every protected exit follows its lexical obligation

Every owner SHALL settle the committed lexical occurrence, including exits without a step ID. For definite exits the owner SHALL persist the intended outcome, verify exact release of the full original group and only then publish progression. For ambiguous exits it SHALL commit the exact quarantine transfer before progression or atomically with the dependent outcome. A pending release SHALL NOT count as a receipt.

#### Scenario: Reconciling effects and governance evidence

- **WHEN** an owner evaluates the disposition of a protected occurrence
- **THEN** Confirming detached work SHALL require the existing trusted stop or effective end-to-end fence for every effect under that token.
- **AND** An elected ambiguity SHALL NOT be cleared by a later rollback observation.
- **AND** A lost governance acknowledgement alone SHALL NOT establish business ambiguity.

#### Scenario: A predicate fails before the first protected step

- **GIVEN** a two-pool lease has activated and no prior protected effect is possible
- **WHEN** an authored condition throws and the governance write is blocked
- **THEN** the original failure and occurrence SHALL remain recoverable without fabricating a step ID
- **AND** no completion timestamp, terminal result or terminal notice SHALL be published while release is blocked
- **AND** after exact release the failure SHALL be published once without re-evaluating the elected predicate or entering its step.

#### Scenario: A condition follows an unresolved submission

- **WHEN** a later condition fails in an occurrence retaining earlier uncertainty
- **THEN** the absence of a dispatch for that condition SHALL NOT clear the earlier uncertainty
- **AND** the complete obligation SHALL transfer to quarantine before publishing the failure.

#### Scenario: A request selector fails before acquisition

- **WHEN** a request selector fails before any reservation is made
- **THEN** the workflow SHALL preserve the structural failure without creating a fictitious grant, dispatch or release.

### Requirement: Only settled protected outcomes may cross a composition seam

On initial execution and takeover the owner SHALL reconcile every pending disposition required by the particular consumer. An unsettled outcome SHALL NOT enable branch or item return, successor item admission using that item's slot, a merge, parent instruction, subsequent acquisition, terminal projection or child terminal notice.

#### Scenario: Continuing after quarantine and acquiring dependent resources

- **WHEN** an owner checks which consumers may proceed after disposition
- **THEN** Committed quarantine settles the exit for ordinary continuation, branch or item return, merge and terminal publication while reserving the exact units.
- **AND** It SHALL NOT authorize a dependent sequential, loop or post-join parent acquisition.
- **AND** Each such acquisition SHALL require exact release of all causally preceding leases on that path.

#### Scenario: Checking scope and generation boundaries

- **WHEN** an owner evaluates workflow progress
- **THEN** Rollover SHALL reject any outstanding obligation in the generation.
- **AND** Scope-local settlement SHALL preserve eligible independent siblings and respect the workflow-wide control election.

#### Scenario: A bounded item awaits release

- **WHEN** a failed or successful protected item parks for settlement
- **THEN** it SHALL relinquish its execution-path token, retain its admission slot and keep its outcome unavailable to either join policy
- **AND** the owner SHALL bound each settlement attempt and yield so an independent eligible sibling can progress within the existing admission and cancellation rules.

#### Scenario: A sibling releases its own slot after takeover

- **GIVEN** two admitted items A and B, one execution path and an eligible successor C
- **WHEN** A remains blocked on an unverifiable receipt across takeover and B settles
- **THEN** B SHALL be able to return and C to use B's slot while A retains its slot and the join remains pending
- **AND** new paths SHALL inherit parent dependencies in their generation. The join SHALL union returned predecessor sets. No lateral sibling or cross-instance DAG dependency is added.

#### Scenario: An inspection join observes a quarantined outcome

- **WHEN** an item has transferred to quarantine and other items remain eligible
- **THEN** both public joins SHALL allow siblings to finish and wait for every outcome without automatically cancelling siblings on failure
- **AND** absent an ancestor stop, `WhenAll` SHALL suppress the success merge on any failure and propagate a single failure directly or multiple failures as `SFE-JOIN-FAILED` in authored order. `WhenAllOutcomes` SHALL merge the ordered success and failure outcomes
- **AND** a dependent acquisition SHALL retain the predecessor identity and a recovery wake without queuing new demand until exact release is confirmed, even after restart.

#### Scenario: Quarantine survives ordinary continuation

- **WHEN** a later instruction, including another loop visit, follows a quarantined exit
- **THEN** the runtime MAY advance unrelated ordinary work but SHALL withhold a dependent acquisition even in a different pool, and SHALL reject `ContinueAsNew` with a generation-wide outstanding lease
- **AND** confirmation SHALL wake the blocked path for fresh control and eligibility checks without authorizing a stale owner or requiring a new acquisition after stop.

#### Scenario: A DAG child finishes protected work

- **WHEN** a workflow acting as a DAG child reaches an unsettled exit
- **THEN** the child SHALL withhold terminal publication and its join notice until the exact disposition is committed
- **AND** its existing terminal commit SHALL atomically include the notice and the separate DAG turn SHALL join the authoritative child once, including on replay. The node SHALL count toward `MaxConcurrentNodes` until terminal join.

#### Scenario: A deadline arrives after a predicate failure

- **WHEN** an unrecoverable root failure wins under the control order
- **THEN** the owner SHALL commit that final election with its intent before deferred cleanup and preserve it through a later deadline while withholding publication until disposition
- **AND** the same failure on a branch or item SHALL remain local, allowing a subsequent winning workflow deadline to suppress the merge during cleanup.

#### Scenario: Stop arrives during settlement

- **WHEN** a stop or deadline competes with pending cleanup
- **THEN** an already elected workflow final decision SHALL survive cleanup
- **AND** without that election the existing control order SHALL apply, suppressing forbidden results, merges and new admissions while preserving every outstanding disposition.

### Requirement: Local continuation decisions survive changes of execution owner
A Durable instance SHALL run cooperative branches under one live logical owner. Inline advancement, ordinary claims, expired-owner recovery and local handoffs SHALL apply one bounded follow-up policy after a committed segment. It SHALL distinguish an existing dispatch admission from a retry requiring admission.

#### Scenario: Locality preserves the ownership boundary

- **WHEN** an owner considers another local segment
- **THEN** Each additional segment SHALL revalidate the exact persisted coordinates, binding and worker eligibility, live authority, deadlines, controls and protected obligations. No local preference SHALL extend a hard limit, force host affinity, suppress a required recovery path or permit distributed execution of one instance's fibers.

#### Scenario: Recovery reaches a committed admission
- **WHEN** ordinary or recovered work ends a segment with the same valid timed admission and local capacity and budgets permit
- **THEN** each path SHALL offer prompt local dispatch through a fresh validated segment without waiting for a subsequent expiry scan
- **AND** either path SHALL preserve a durable successor if dispatch must yield

#### Scenario: Zero backoff crosses a segment boundary
- **WHEN** a known retryable failure makes another attempt immediately eligible
- **THEN** the owner SHALL commit the next admission before physical entry and preserve operation identity, advance the retry ordinal once and establish its attempt deadline at admission within the workflow deadline
- **AND** it SHALL yield at the bounded visit limit without consuming a business retry for scheduling alone

#### Scenario: A local successor loses authority
- **WHEN** a stop, cancellation, deadline, incompatible binding, ownership loss or ambiguous commit intervenes before a follow-up
- **THEN** the worker SHALL withhold new business entry until the committed position and pending duties permit it
- **AND** a replacement SHALL reconcile the same committed generation under its own valid authority without accepting a stale result

#### Scenario: A cold wait resumes elsewhere
- **WHEN** an instance suspends and a callback reaches a host without its definition
- **THEN** the suspended owner SHALL release authority and acceptance SHALL retain the durable handoff for a compatible worker
- **AND** resumed branches SHALL remain local to the active owner while independent instances can advance elsewhere

#### Scenario: A driver loop encounters a mandatory yield
- **WHEN** an inline, claimed or recovered visit loops into another segment or reports an exhausted budget with a pending dispatch
- **THEN** each fresh segment SHALL count against the same bounded visit and a mandatory yield SHALL take precedence over the dispatch hint
- **AND** the worker SHALL preserve the durable obligation, relinquish the exhausted turn and require a new fair admission before further business work

### Requirement: Continuation admission reuses free workers fairly
The host SHALL share one bounded continuation worker budget between ordinary claims and expired-owner recovery. It SHALL reserve capacity before assigning work, bound prefetch and outstanding work, and refill available workers without an unrelated batch completion barrier.

#### Scenario: Workers remain available under load

- **WHEN** the host schedules ongoing work
- **THEN** Under continued eligibility, advancing clocks and available storage, repeated local progress and recovery SHALL yield fairly to other waiting keys. Control handling, physical returns and claim cleanup SHALL remain serviceable under load. Existing claim dispositions, admission budgets and failure accounting SHALL apply.

#### Scenario: A long sibling holds one permit
- **WHEN** one body remains active, another continuation becomes due and a worker is available
- **THEN** the host SHALL offer the eligible continuation at the next service opportunity without waiting for the long body to return
- **AND** occupied and reserved permits together SHALL stay within the continuation limit

#### Scenario: Ordinary scheduling and recovery compete for one slot
- **WHEN** a hot key repeatedly yields while ordinary and recovery work for other keys is eligible
- **THEN** the host SHALL give each source progress across successive free visits and SHALL rotate past unavailable or repeatedly failing keys
- **AND** the host SHALL retain distinct claim identities and the last durable recovery path when keys coincide

#### Scenario: Failure or shutdown interrupts refill
- **WHEN** a claim fails, a batch partly completes or shutdown starts with deliveries reserved
- **THEN** the host SHALL observe faults, honor backoff, return unused capacity and conditionally settle or release each delivery it still owns
- **AND** shutdown SHALL stop new admission and drain admitted work under one existing deadline with durable recovery for unresolved work

### Requirement: Local continuation notifications are advisory
Local notifications SHALL be bounded, coalescible, nonblocking and emitted only after a committed runnable obligation. A notification SHALL only request a fresh eligible work scan. Periodic continuation discovery and independent expired-owner recovery SHALL remain sufficient for progress across hosts. Notifications SHALL NOT convey authority, acknowledge delivery, reset backoff, or require a peer connection.

#### Scenario: A timer commits while the pump is idle
- **WHEN** local timer handling commits runnable work and a notification reaches an idle pump with capacity
- **THEN** the pump SHALL request an early normal claim under the same capability filters and authority checks
- **AND** a failed or rolled-back timer operation SHALL publish no success notification

#### Scenario: Signals repeat, arrive late or disappear
- **WHEN** signals are dropped, duplicated, reordered, saturated, or delivered only to an incompatible host
- **THEN** a compatible host SHALL still discover the committed work and SHALL prevent additional business entry caused solely by a stale or duplicate signal
- **AND** a signal flood SHALL neither postpone periodic recovery nor create unbounded pending work

#### Scenario: Host loss leaves entry uncertain
- **WHEN** the host disappears after possible entry and before the result commits
- **THEN** only existing recovery rules MAY permit physical redispatch, under live authority with the same operation, ordinal and absolute deadline, a fresh physical identity and all applicable protected evidence
- **AND** the runtime SHALL accept at most one winning outcome and SHALL reject stale results and dispatch past a winning stop or elapsed deadline

### Requirement: Durable continuation visits bound workers and additional records separately
One Durable pump SHALL account for worker reservations and additional continuation record reservations across its scheduler, concurrent one-shot callers and recovery. With worker limit W, extra limit E, per-instance limit K and per-read limit B, it SHALL reserve workers before claiming, share W with expired-owner recovery and reserve extra records without waiting. At all times reserved plus occupied capacity SHALL stay within each respective limit.

#### Scenario: The provider receives the tightest bound

- **WHEN** the pump requests a grouped claim
- **THEN** For grouped claims with r reserved workers and e reserved extras, the provider SHALL receive a limit no greater than the minimum of B, the caller's current row limit, r + e and r times K. The pump SHALL verify the response against every requested bound and reject duplicate record IDs even across different attempts before starting a visit.

#### Scenario: Reservation lifetime follows cleanup

- **WHEN** the pump manages admission and outstanding claims
- **THEN** The pump SHALL return unused capacity promptly, hold assigned capacity through attempt cleanup and account for each returned record. The limits apply to local admission, excluding residual database leases after uncertain outcomes or process loss. No extra reservation SHALL authorize a worker, dispatch, longer visit or additional business retry.

#### Scenario: A free worker can take several signals for one instance
- **WHEN** one worker and two extra permits are available, K is three, the read allows three and the selected instance has five eligible signals
- **THEN** the pump SHALL admit up to three signals together using one worker and at most two extra permits
- **AND** the other signals SHALL remain recoverable without another local admission for that active key

#### Scenario: Spare capacity is exhausted while a sibling blocks
- **WHEN** no extra permits remain and a worker becomes available while another visit is blocked
- **THEN** ordinary discovery SHALL remain able to take a first record without waiting for extras, a coalescing timer or completion of the blocked visit
- **AND** due ordinary and recovery sources SHALL retain their existing fair turns even with a single worker

#### Scenario: A small read fills its key allowance
- **WHEN** W is two, B is one, both slots are free and the first visit blocks with another eligible key waiting
- **THEN** the next scheduling opportunity SHALL offer the remaining slot to that peer without waiting for a completion, notification or polling interval

#### Scenario: Claims race with stop or exceed their request
- **WHEN** a claim fails, exceeds a requested bound, or returns after admission has stopped
- **THEN** no invalid or stopped batch SHALL start a visit and all known outstanding attempts SHALL receive conditional cleanup
- **AND** reservations SHALL return exactly once on completion of cleanup, retaining lease recovery on uncertain outcomes

### Requirement: One continuation visit preserves each attempt and its durable outcome
The pump SHALL validate each returned continuation independently, admit at most one active visit per trusted instance in its admission loop and preserve existing single-owner authority across callers and hosts. A group SHALL run one bounded drive from reloaded committed state. The runtime SHALL revalidate authority and capability, controls, deadlines, protected obligations and eligibility, including after takeover.

#### Scenario: A grouped drive has one outcome

- **WHEN** the runtime processes a grouped visit or stops
- **THEN** The runtime SHALL apply DR-034 and DR-036 once per advancement outcome with conditional disposition per included record and attempt. It SHALL NOT synthesize progress, skip terminal cleanup, multiply failure accounting by group size or acknowledge a record based only on sharing an instance. A stop SHALL close admission, preserve the shared drain deadline and leave unresolved work recoverable.

#### Scenario: A bad signal shares an instance with valid work
- **WHEN** an otherwise eligible group contains an unreadable payload, a signal whose payload is not yet due and a valid signal
- **THEN** the pump SHALL poison the malformed attempt, conditionally release the early one and apply only the valid drive outcome to the remaining attempt

#### Scenario: Progress, failure and interruption remain distinguishable
- **WHEN** several validated records share a visit that yields, fails or loses its owner
- **THEN** exhaustion of a runnable segment SHALL permit dispatch acknowledgement only with committed successor evidence, a qualifying failure SHALL count once, and a stale owner SHALL NOT settle a newer attempt
- **AND** cancellation, timeout, control-only takeover, protected cleanup and physical returns SHALL retain their existing service and fencing

#### Scenario: A host stops between conditional settlements
- **WHEN** a host settles one attempt and disappears with others outstanding
- **THEN** the settled attempt SHALL remain settled and a compatible host SHALL be able to reclaim remaining eligible work after expiry, subject to live-key exclusion and fresh execution authority
- **AND** the recovery SHALL preserve operation identity, retry budget, protected-effect evidence and at most one winning outcome

### Requirement: Durable hosts schedule discovery and stop from the frozen policy
Durable workers SHALL use `ContinuationPumpInterval` for periodic ordinary discovery and auxiliary sweeps, `ExpiredOwnerScanInterval` for independent expired-owner discovery, `OutboxPumpInterval` for hosted outbox loops, `TimerSweepInterval` for timer sweeps and `OperationalSweepInterval` for operational maintenance.

#### Scenario: Failure pacing preserves scheduling guarantees

- **WHEN** a hosted cycle fails or the scheduler resumes discovery
- **THEN** `TransientFailureBackoff` SHALL pace failed hosted cycles through the shared failure boundary. Preserve producer wakeups, initial discovery, fair source rotation, refill, control and eligibility rules.

#### Scenario: Different clocks compete with continuous wakeups
- **WHEN** ordinary pulses continue and an expired-owner scan becomes due
- **THEN** the scheduler SHALL keep recovery eligible for the next fair opportunity under the shared worker bound even with one worker
- **AND** a configured scan tick SHALL NOT confer execution authority or bypass expiry checks

#### Scenario: A cycle fails while the host is running
- **WHEN** a guarded cycle fails outside stop cancellation
- **THEN** the boundary SHALL use the configured cancellable delay and existing diagnostics without changing persisted retry counts or times

#### Scenario: An entered visit is still running at shutdown
- **WHEN** service or application stopping first signals
- **THEN** stop admission immediately, signal cancellation of remaining entered work at `ContinuationDrainTimeout` and bound conditional cleanup by that same origin plus the drain and four seconds
- **AND** an earlier outer stop budget SHALL NOT be extended and unresolved duties SHALL remain recoverable without inferring workflow cancellation or physical return

### Requirement: Durable segment admission uses the configured worker budget
The worker runtime SHALL apply `MaxCommandsPerSegment` and `MaxSegmentDuration` to entry and resumed drives. Required shared turns and follow-ups SHALL use the component-wise minima of those settings and 32 commands and one second. Each follow-up SHALL additionally admit at most one command. Keep at most three follow-ups, two dispatch opportunities and one immediate retry admission per visit. Preserve independent decision, settlement, path and control limits.

#### Scenario: Inline work reaches the configured limit
- **WHEN** an inline or resumed normal segment has committed the configured command count or reached the elapsed deadline at an admission boundary
- **THEN** admit no further operation in that segment and preserve the established durable path to resume runnable work
- **AND** running code SHALL retain its existing cooperative cancellation and timeout semantics

#### Scenario: A host configures a tighter command bound
- **WHEN** the configured limits are one command and 30 seconds
- **THEN** shared and follow-up work SHALL admit at most one command with a one-second admission deadline and resume eligible work across segments when admission fits the time budget

#### Scenario: The provider check consumes the first admission window
- **WHEN** mandatory checks exhaust the elapsed limit before any command can start
- **THEN** report the no-progress yield, preserve a retryable wake without poison or a tight rescan loop and admit no further work in that segment
- **AND** eligible work SHALL resume when a later visit can admit it within budget

### Requirement: Continuation policy changes preserve durable failure history
On the next attributable failed advance, the handling worker SHALL apply `ContinuationMaxDriveAttemptsBeforePark` to the resulting consecutive count at the unresolved committed position. Below threshold it SHALL persist eligibility after the configured `ContinuationInitialFailureBackoff` doubled for each subsequent failure and capped at 60 seconds. At or above threshold it SHALL follow DR-036 quarantine.

#### Scenario: Failure accounting uses provider time

- **WHEN** a worker applies the continuation failure policy
- **THEN** Use authoritative provider time under exclusion per DR-015 for the recorded failure date, next eligible time and fresh due check before every drive. Preserve classification, reset, conflict and fencing rules. Count a grouped drive once. The policy SHALL NOT govern inbox handoff, business retries or workflow-event delivery.

#### Scenario: A replacement host lowers the threshold
- **WHEN** a position has two recorded failures and a future retry date and another worker uses a threshold of two
- **THEN** honor the stored date and count, with no retroactive quarantine
- **AND** quarantine on the next attributable failure at that position, or clear the streak on successful progress or a conclusive stale or no-op result

#### Scenario: A retained earlier signal reaches a peer with a skewed clock
- **WHEN** a replacement or recovering worker encounters an older signal for a position with a recorded retry date
- **THEN** the serialized eligibility decision SHALL honor provider time and the current committed position regardless of a faster or slower local clock
- **AND** the peer SHALL NOT drive early or let local clock skew indefinitely suppress eligible work

#### Scenario: Several attempts cover one failed visit
- **WHEN** a grouped drive fails at one position below the threshold
- **THEN** persist one failure increment and one due time regardless of group size and preserve the disposition of each attempt
- **AND** large streaks SHALL saturate the delay without arithmetic wraparound

#### Scenario: A publication predates the new host
- **WHEN** a worker starts with different retry settings or a new `WorkflowEventFailureLimit`
- **THEN** honor existing publication limits, inbox handoff evidence and previously quarantined states without reinterpretation

### Requirement: Ordinary distributed permits follow exact physical activity
The engine SHALL reuse the authoritative activity deadline of the admitted physical dispatch without a separate periodic permit writer. A cached deadline SHALL trigger a serialized recheck. Only confirmed physical return or authoritative expiry of that exact ordinary grant SHALL permit reclamation. Late decisions SHALL be fenced. Neither time nor ordinary release SHALL settle a protected lease or attest an external effect.

#### Scenario: Healthy long operation
- **WHEN** a cached deadline passes but the matching dispatch has renewed its activity
- **THEN** a contender retains the existing grant and refreshes the next check without exceeding the configured valid count
- **AND** host liveness and unrelated workflow renewals cannot extend this grant

#### Scenario: Hung body and committed fence
- **WHEN** the workflow commits an irreversible stop or timeout fence for this body
- **THEN** the engine requests cancellation, rejects late publication and freezes ordinary capacity renewal at the last confirmed activity deadline, allowing earlier release on physical return
- **AND** continued physical observation for other safety duties cannot extend the frozen horizon

#### Scenario: Stop request precedes the irreversible fence
- **WHEN** a cancellation request is accepted while a physical invocation remains live
- **THEN** the request alone neither releases capacity nor proves a terminal result. The first committed irreversible fence for that dispatch records the horizon from the winning activity observation once. Subsequent fences and late activity cannot move it
- **AND** a host-local body continues to occupy its slot until physical return

#### Scenario: Partition and late return
- **WHEN** activity expires and a replacement takes capacity while the former worker continues running
- **THEN** the old grant cannot renew, release replacement capacity or commit a stale result
- **AND** suspected overlap is observable even though valid grants stay bounded

#### Scenario: Evidence is unreadable
- **WHEN** an authority record is absent, corrupt or belongs to another incarnation
- **THEN** the affected resource fails closed with diagnostics and a recoverable check instead of inferring an expiry or settling protected work

### Requirement: Ordinary saturation suspends visits and promptly wakes eligible work
The engine SHALL park the exact occurrence before author entry, release its mutation turn, execution-path token and continuation visit, and keep eligible siblings and unrelated work serviceable. The parked request SHALL consume no new attempt time, start, business retry or worker failure budget. Previously committed absolute deadlines, workflow controls, ForEach membership and DAG admission SHALL retain their own semantics.

#### Scenario: Unrelated work under saturation
- **WHEN** eight visits contend for two slow slots and an unrelated ninth workflow arrives
- **THEN** six denied requests can relinquish their workers and the ninth can start before either active body returns
- **AND** waiting beyond the owner renewal window does not cancel the start or require a live owner to keep the wait alive

#### Scenario: Release or timed eligibility
- **WHEN** a return, expiry, cancellation, rate boundary or policy review makes a request eligible
- **THEN** durable state identifies bounded due work and a local post-commit coalesced signal prompts the scheduler to check it at the next service opportunity
- **AND** duplicate, delayed or absent hints cannot grant work, erase a deadline or disable independent periodic recovery by another compatible host

#### Scenario: Rate-only wait and lost wake
- **WHEN** all bodies have returned and only the rolling window prevents a start
- **THEN** a live scheduler arms the earliest due time without requiring a release. If the registering host dies and every local signal is lost, bounded periodic discovery by a compatible host recovers the exact waiter
- **AND** duplicate discoveries neither authorize work nor debit the budget

#### Scenario: Siblings, retry and shutdown
- **WHEN** one occurrence waits for a resource and another sibling becomes runnable or a host drains
- **THEN** the sibling can advance under existing path limits, a fresh attempt deadline begins only at admission, and shutdown leaves recovery possible
- **AND** neither a blocked ForEach member nor a started DAG child loses its independent admission merely because the step is parked
