## Purpose

Define the acceptance, provider-invariant, and traceability expectations that protect OrcaCore from semantic regressions during rebuild and future development.
Qualify ordinary admission separately from protected recovery for each supported scope.

## Requirements

### Requirement: Acceptance scenarios remain executable across runtime modes
The project SHALL maintain application-interface acceptance scenarios for every declared ephemeral and durable capability, with provider-backed validation where persistence or external infrastructure is required. Kernel-only tests SHALL NOT count as evidence that a missing public path is complete.

#### Scenario: Feature is declared complete
- **WHEN** a first-release capability is considered implemented
- **THEN** its complete developer journey executes through approved public application entry points in every supported mode

### Requirement: Known workflow-engine failure patterns stay covered
The regression suite SHALL exercise the workflow failure cases listed below.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The project SHALL cover duplicate/conflicting events, ambiguous wait-pair rejection, pending-inbox ordered reuse, event/wait/timer races, cold activation, start-or-deliver, committed-snapshot fanout, outbox dispatch ambiguity, branch/item ordering, nonempty root-only `Parallel`, once-only/suppressed merges, selector replay, crash recovery and same-attempt redispatch, competing drivers, structural fingerprint drift plus required opaque-code version bumps, detached attempt state, step-timeout late overlap, workflow deadlines, host/definition compatibility, unknown-pool rejection, lease ambiguity/quarantine, grant/cancel and confirmation precedence, creation-versus-current pool capacity, resource-governance conflicts, and DAG child reattachment.

#### Scenario: Regression-prone behavior changes
- **WHEN** a contributor changes wait, join, fan-out, timeout, persistence, routing, lease, DAG, or lifecycle logic
- **THEN** targeted regressions and adjacent schedule/crash cases continue to guard the affected behavior

### Requirement: Provider invariants are explicit
The project SHALL verify that each supported storage, projection, and messaging adapter preserves its declared contract, exact ordinal strong-value equality, certified `orcacore-json-v1` payload detachment, structural fingerprints, complete structured envelopes, step-operation coordinates, deadline state, and one expected-version serialized resource-governance aggregate, or explicitly declares unsupported capabilities.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Both shipped relational providers SHALL pass the complete shared provider-certification suite plus provider-native restart, competing-host, migration-journal, schema, retention, maintenance, poison, and pressure tests against real storage. Governance certification SHALL verify one consistent latest-record/version/partition view for current-state recovery, empty and damaged heads, defensive payload ownership, same-state recovery on valid histories, and contended append retries. Experimental SQL Server certification SHALL distinguish a legacy absent version from a malformed explicit version and verify that a legacy read performs no write. A coherently shortened legacy history does not establish corruption by itself. It SHALL independently exercise explicit full-history `LoadAsync`, per-record format/checksum/payload-copy validation, whole-stream defensive copy and exact `1..Version` continuity through `ResourceGovernanceStream.Create`, and non-empty `expectedVersion + 1..N` whole-batch append with no partial commit.

Public-surface verification SHALL also prove that every caller-created string-backed strong value exposes only its private-constructor/`Create(string)` construction path and that runtime-created identities expose no public constructor or `Create` factory. Reflection, source, and clean-consumer guards SHALL reject the superseded `new EventName(...)`-style construction and any mixed family that offers both constructor and factory aliases.

#### Scenario: New provider adapter is introduced
- **WHEN** a new durable store, projection, or dispatcher is added
- **THEN** role-specific certification proves behavioral parity and documented capability limits without relying on provider-default collation or truncation

#### Scenario: Explicit governance history contains a malformed stream
- **WHEN** certification injects a negative/mismatched version, null entry, gap, duplicate, reordering, unsupported format, bad checksum, or mutation of the source list/payload after construction
- **THEN** explicit history validation fails or the accepted immutable value remains unchanged, and no aggregate transition is applied

#### Scenario: Current recovery is independent of prior state records
- **WHEN** equal valid current snapshots follow different lengths of retained history
- **THEN** the engine deserializes and validates one aggregate state per nonempty load and recovers the same ownership, queue order, management and idempotency results as full replay

#### Scenario: Measure provider costs separately
- **WHEN** certification varies history length at fixed current state and separately grows retained current identities
- **THEN** it records returned records and bytes, physical provider work, latency and allocation; PostgreSQL reads the committed head and latest record in one indexed statement without scanning historical payloads, and experimental SQL Server reports its full-document I/O separately

### Requirement: Documentation and tests remain traceable to requirements
Requirements, acceptance criteria, architecture notes, and executable tests SHALL stay traceable enough that contributors can map a runtime behavior from spec to docs to code validation.

#### Scenario: Contributor investigates a missing behavior
- **WHEN** a contributor needs to understand whether a behavior is intentional, planned, or regressed
- **THEN** they can follow the trace from specification to supporting docs and tests without relying on chat history alone

### Requirement: Developer-surface reconciliation gates implementation
Implementation SHALL follow the reviewed declaration and reconciliation process below.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The authoritative selected-mode matrix, exact declaration companion `docs/specs/17-public-authoring-contract.cs`, and this change SHALL agree on every concrete workflow signature, the four exact non-nullable `End` overloads, staged typed workflows, nonempty root-only fixed `Parallel`, bounded root-only `ForEach`, nested fan-out absence, success/failure-only joins, one cold-capable `Wait`, scoped-only leasing, deadlines, `StepOperationId` plus attempt-ordinal replay, complete typed DAG/facade contracts, host compatibility, role-specific hosting, package separation, and deferred/removed absence. Every task 3.1 through 3.12, including 3.11a through 3.11d, SHALL be required and independently approved before task 4.0 or product source work proceeds.

#### Scenario: Guard packet describes a superseded contract
- **WHEN** a compile/reflection/behavior fixture still expects `WaitLong`, `Yield`, public `RunExternalJob`, Saga, `WhenFirst`, public children, nested `Parallel`, durable root `ForEach` absence, point acquisition, author TTL, renewal, or time-only reclaim
- **THEN** Phase 0 remains open and the fixture is replaced rather than making product source conform to it

### Requirement: Structured-fiber changes follow test-first verification
Each implementation slice that changes compilation, scheduling, scope lifecycle, merge, ownership, or replay SHALL begin with a failing executable test for the intended behavior or reproduced defect before production code is changed.

#### Scenario: Contributor implements a scope transition
- **WHEN** a new scope behavior or defect fix is started
- **THEN** the affected test suite first demonstrates the missing behavior and then passes after the implementation change

### Requirement: A reference model verifies schedule independence
The project SHALL maintain deterministic reference-model coverage for fixed branches and bounded items across completion permutations, internal turn schedules, duplicate deliveries, replay points, and crash points.

#### Scenario: Generated completion schedules are evaluated
- **WHEN** the same definition and branch/item results execute under different seeded schedules
- **THEN** every run produces the same ordered results, single merge, parent state, and exact residual obligations

### Requirement: Crash tests cover every scope commit edge
Durable verification SHALL inject restart or lost-response conditions after scope creation, item snapshot commit, each branch/item result, final terminal result, before/after merge, before first step dispatch, after external effect with lost response, before attempt transition commit, after step-attempt deadline, after operation identity/attempt-ordinal allocation, lease request commit, grant, quarantine, release, and DAG node child start.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Attempt crashes SHALL prove redispatch reuses operation ID, attempt ordinal, and absolute deadline without consuming policy budget. Lease handoff crash coverage SHALL use only the deterministic friend certification seam at the four post-commit barriers `WorkflowPendingObligationCommitted`, `GovernanceReservationCommitted`, `WorkflowActivationCommitted`, and `GovernanceOwnershipConfirmed`; sleep/timing races or provisional command/fact APIs SHALL NOT satisfy task 3.11d.

#### Scenario: Crash occurs after final result but before merge
- **WHEN** the final required result commits and the host stops before merge commits
- **THEN** restart performs one merge from persisted ordered inputs without rerunning completed bodies

#### Scenario: Host is stopped at each lease handoff barrier
- **WHEN** the friend gate signals and blocks after each named durable commit and certification stops the host before the next protocol command
- **THEN** restart completes or compensates the same occurrence without a ghost/double grant and repeated barrier facts remain equal

### Requirement: Provider suites round-trip real fiber envelopes
Provider certification and relational integration suites SHALL persist, load, claim, replace-host, and resume real nested branch/item envelopes including committed bounded item snapshots, typed pending results, workflow/step deadlines, operation occurrence coordinates, and exact durable lease obligations.

#### Scenario: Provider host is replaced during nested execution
- **WHEN** one host stops with runnable/parked nested scopes and another host resumes
- **THEN** the provider preserves scheduling, identities, results, deadlines, ownership, and continuation behavior

### Requirement: Runtime parity covers structured composition
Acceptance coverage SHALL execute equivalent portable definitions in both modes and compare business output, fixed outcome metadata, authored/index result order, merge behavior, lifecycle state, timeout decisions, and residual cleanup. Durable-only recovery details MAY differ without changing authored meaning.

#### Scenario: Root Parallel and bounded root ForEach run in both modes
- **WHEN** equivalent definitions receive the same branch/item results and events
- **THEN** both modes produce the same typed parent output and leave no orphan waits, timers, or obligations

### Requirement: Every code and test removal has complete burden-of-proof evidence
The project SHALL maintain an exhaustive reviewed ledger for every physically deleted,
project-orphaned, or compile-excluded production file/symbol family and every retired test
declaration.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Each production entry SHALL be classified exactly as removed, replaced/relocated,
deferred, or dead/duplicate and SHALL cite its normative requirement, current owner or future task,
recovery location, and executable evidence. Removing a prohibited application facade SHALL NOT
remove still-required runtime, provider, host/operator, persistence, observability, retention, or
cleanup behavior. Compile failure after an API reshape, `<Compile Remove>`, solution exclusion,
aggregate passing counts, and the existence of a successor method SHALL NOT satisfy this
requirement.

#### Scenario: Obsolete application facade carried an operator capability
- **WHEN** broad application statistics, query, archive, purge, hosting, or observer members are removed
- **THEN** verification proves their required application signatures are absent while every retained provider/operator projection, BCL diagnostic, retention, cleanup, and restart behavior executes through its approved owner

#### Scenario: Retired declaration names a successor
- **WHEN** a retired `[Fact]` or `[Theory]` is mapped to an active test or scenario
- **THEN** the crosswalk proves equivalent setup, invoked boundary, failure or crash schedule, persistence/restart point, and assertions rather than merely resolving the successor coordinate

#### Scenario: Provider project or migration is removed
- **WHEN** a provider project, adapter, migration, or certification binding leaves the active build
- **THEN** its ship/defer/replace/remove disposition agrees with the package manifest and tasks, a greenfield first-create schema needs no compatibility DDL, and no still-required provider behavior or test obligation becomes orphaned

#### Scenario: Section exit target is frozen
- **WHEN** Section 7 is proposed for independent approval
- **THEN** all packaged assemblies have reviewed current-build and fresh-package API baselines, the package feed is rebuilt from the frozen source, the deletion ledger has zero unresolved entries, and no reflection bridge substitutes for the approved typed package boundary

### Requirement: Public surfaces are approved mechanically
Each of the exact 12 packaged assemblies SHALL have one approved deterministic public baseline
covering every externally visible type, constructor, method, property, field, event, generic
arity/constraint, modifier, and signature.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Verification SHALL compare the current build and fresh
packages, reject missing or extra inventory, and fail on unreviewed additions, removals,
placeholder symbols, wrong-tier placement, or aliases for superseded APIs. Qualified metadata and
source guards SHALL additionally reject non-public placeholders for removed concepts.

#### Scenario: Implementation type becomes public
- **WHEN** a contributor publishes a hosted loop, checkpoint mapper, converter, compiler type, test profile, or integration-specific DTO
- **THEN** the baseline fails until a supported external scenario and correct tier are approved

### Requirement: Selected-mode capability separation is compile verified
Consumer fixtures SHALL prove presence of the complete approved root/nested surface and absence of unsupported, deferred, removed, and wrong-mode members.

#### Scenario: Ephemeral fixture compiles
- **WHEN** a consumer authors staged typed ephemeral workflows
- **THEN** ephemeral lambdas, nested `If`, root `Parallel`, bounded root `ForEach`, `WhenAll*`, descriptor-based `Wait`, delays, and timeouts compile while durable ingress/publish, nested fan-out, durable leasing/continue-as-new, and every deferred/removed member are unavailable

#### Scenario: Durable fixture compiles
- **WHEN** a consumer authors staged typed durable workflows
- **THEN** named steps, nested `If`, root `Parallel`, bounded root `ForEach`, `WhenAll*`, descriptor-based cold-capable `Wait`, durable `Publish`, deadlines, scoped leasing, and root continue-as-new compile while lambdas, transient pools, nested `Parallel`/`ForEach`/`While`, and deferred/removed members are unavailable

#### Scenario: Lease nested fixture compiles
- **WHEN** durable root, conditional, branch, and item bodies author one lexical acquisition with no active ancestor
- **THEN** acquisition compiles, its dedicated leased builder omits all fan-out, nested acquisition, and continue-as-new, sequential root-loop scopes compile, and hand-built ancestry conflicts report exact `SFE-AUTH-LEASE-001/003` locations

### Requirement: Typed workflow contract is compile and behavior verified
Fixtures SHALL check the typed workflow surface at compilation and execution.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Fixtures SHALL prove staged `Init`/body/`End`, exactly four completion overloads per mode with eager null rejection, all four resultful/resultless definitions and references, fixed outcome metadata, output atomicity, builder stage restrictions, definition fingerprint conflict, mode-specific application-configuration `AddWorkflow`, exact-reference `GetRequiredHandle`, absent/stale-reference failure, atomic staged-batch bootstrap before progression, and the common registry's deterministic mode/static-pool/dispatcher/fingerprint compatibility ordering with no mutation on failure.

#### Scenario: Resultful definition completes
- **WHEN** a typed input is initialized, processed, and projected by `End<TOutput>`
- **THEN** one atomic terminal commit makes typed output and optional fixed outcome available through the typed handle

#### Scenario: Completion stage is inspected
- **WHEN** a consumer reaches the completion builder
- **THEN** only `Build` and `TryBuild` remain available

#### Scenario: Completion overload baseline is inspected
- **WHEN** guards inspect each ephemeral and durable root builder
- **THEN** only the two resultless and two resultful `End` overloads exist, and explicit null selector/outcome calls throw `ArgumentNullException`

#### Scenario: Application configuration is repeated on a replacement host
- **WHEN** a replacement host stages the same exact definition batch in a different module-call order
- **THEN** preflight installs the same catalog before any pump starts, exact duplicates are idempotent, and cold exact-reference lookup succeeds

### Requirement: Diagnostic codes and authored locations are a complete stable contract
Phase 0 guards SHALL baseline every emitted build/runtime code below, reject an undocumented code or one code assigned to more than one meaning, and prove `Build` exception diagnostics and `TryBuild` diagnostics have identical codes, severity, primary/related locations, and canonical order where both paths are reachable.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Message text is explanatory and noncontractual.

The complete workflow compiler/runtime catalog is:

- `SFE-AUTH-ROOT-001` `MissingRootInit`;
- `SFE-AUTH-ROOT-002` `MultipleRootInit`;
- `SFE-AUTH-ROOT-003` `MissingRootTerminal`;
- `SFE-AUTH-ROOT-004` `MultipleRootTerminal`;
- `SFE-AUTH-PATH-001` `IncompleteSuccessfulPath`;
- `SFE-AUTH-CAP-001` `CapabilityNotAvailable`;
- `SFE-AUTH-BRANCH-001` `DuplicateBranchIdentity`;
- `SFE-AUTH-BRANCH-002` `MissingBranchReturn`;
- `SFE-AUTH-BRANCH-003` `MultipleBranchReturn`;
- `SFE-AUTH-BRANCH-004` `EmptyParallelScope`;
- `SFE-AUTH-JOIN-001` `MissingJoin`;
- `SFE-AUTH-JOIN-002` `InvalidMergeContract`;
- `SFE-AUTH-DECORATOR-001` `MisplacedDecorator`;
- `SFE-AUTH-DEADLINE-001` `DuplicateWorkflowDeadline`;
- `SFE-AUTH-LIFECYCLE-001` `SupersededBuilderHandle`;
- `SFE-AUTH-LIFECYCLE-002` `JoinAlreadySelected`;
- `SFE-AUTH-LIFECYCLE-003` `FrozenAuthoringSession`;
- `SFE-AUTH-LIFECYCLE-004` `ExpiredLexicalBuilderHandle`;
- `SFE-AUTH-LIFECYCLE-005` `ConcurrentAuthoringConflict`;
- `SFE-AUTH-LOOP-001` `NonProgressingLoop`;
- `SFE-AUTH-LEASE-001` `LeaseAncestryConflict`;
- `SFE-AUTH-LEASE-003` `LeaseBlocksContinueAsNew`;
- `SFE-TYPE-001` `IncompatibleStateOrResultType`;
- `SFE-TYPE-002` `CodecUnsupportedShape`;
- `SFE-LIMIT-001` `InvalidForEachLimit`;
- `SFE-RUN-001` `NonQuiescentContinueAsNew`; and
- `SFE-RUN-002` `LeaseAncestryViolation`.

The complete DAG build catalog is `DAG-AUTH-NODE-001` `DuplicateNodeIdentity`; `DAG-AUTH-DEPENDENCY-001` `DuplicateDependency`; `DAG-AUTH-DEPENDENCY-002` `SelfDependency`; `DAG-AUTH-DEPENDENCY-003` `Cycle`; `DAG-AUTH-DEPENDENCY-004` `ForeignPlanReference`; `DAG-AUTH-MAP-001` `MissingMapInput`; and `DAG-AUTH-MAP-002` `DuplicateMapInput`. Opaque mapper violations use only the runtime node failure code `DAG_INPUT_MAPPING_INVALID`, never a fabricated build diagnostic.

`AuthoredLocation.Value` SHALL use the exact grammar `workflow:$` or `dag:$` followed by zero or more slash-delimited tokens from `n:dddddddd`, `if:true`, `if:false`, `while:body`, `parallel:dddddddd`, `foreach:body`, `lease:body`, and `dag-node:dddddddd`. Every ordinal is zero-based and formatted as exactly eight invariant-culture decimal digits. Values SHALL contain no localized or free-form message text. A synthetic root diagnostic uses the applicable bare `workflow:$` or `dag:$`; all primary/related location lists SHALL be de-duplicated and sorted by `AuthoredLocation.Value` using ordinal string comparison. Stable public exception/failure codes SHALL additionally match the authoritative document-17 exception catalog.

#### Scenario: Every diagnostic fixture is enumerated
- **WHEN** Phase 0 generates one minimal failing workflow/DAG fixture for each applicable catalog entry and runtime defense
- **THEN** every expected code is emitted with the exact meaning/location grammar, no undocumented or duplicate-meaning code appears, and `Build`/`TryBuild` parity holds

#### Scenario: Nested diagnostic locations are produced
- **WHEN** diagnostics identify nested conditional, loop, parallel, item, lease, or DAG-node paths
- **THEN** primary and related locations use only canonical grammar tokens, zero-based eight-digit ordinals, invariant ordering, and no message-derived text

#### Scenario: Decorator is misplaced eagerly
- **WHEN** retry, timeout, or transient-pool decoration has no valid immediately preceding business step or is duplicated for that step
- **THEN** the fluent call throws the catalogued `SFE-AUTH-DECORATOR-001` failure at its canonical authored location rather than inventing a compile-time C# error or undocumented code

#### Scenario: Workflow deadline is repeated eagerly
- **WHEN** a second `CompleteWithin` call is authored
- **THEN** it throws `SFE-AUTH-DEADLINE-001` with the second call primary, first call related, and the first deadline unchanged

### Requirement: Authoring lifecycle, fingerprint coverage, and failure provenance are executable
Verification SHALL prove the `Open`/`JoinPending`/`Frozen` session lifecycle, successor-epoch root
façades, expired callback handles, one atomic winner for concurrent authoring, unchanged graph for
each rejected lifecycle operation, root-terminal frozen snapshots, and repeated-build structural
stability.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

It SHALL prove the structural fingerprint includes exactly inspectable authored
structure plus codec format and excludes compiler format, mode, definition identity/version, every
compiler option, opaque code, and author contributors. It SHALL also prove failure provenance
attaches at failure creation, root/branch/item occurrence constructors are runtime-only, one-failure
propagation is unchanged, multiple causes retain ordered individual provenance, and the closed
`root`/`branch`/`item` discriminator allowlist round-trips through `orcacore-json-v1`.

#### Scenario: Completion builder observes a frozen snapshot
- **WHEN** a stale façade attempts mutation after root terminal selection and the completion builder is invoked repeatedly
- **THEN** the mutation receives its lifecycle code, the graph is unchanged, and every build has equal structure, ordered diagnostics, and fingerprint

#### Scenario: Non-authored fingerprint input changes
- **WHEN** compiler format, workflow mode, definition identity/version, or one compiler option changes without changing authored structure or codec format
- **THEN** the structural-fingerprint guard requires equality and verifies compatibility through the separately owned binding

#### Scenario: One failed item is projected
- **WHEN** one `ForEach.WhenAll` item failure is detached and round-tripped
- **THEN** its authored location and item index remain intact without a synthesized join aggregate

### Requirement: Join and bounded fan-out semantics are executable
Tests SHALL exercise the specified root fan-out, ordering and join behavior.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Verification SHALL cover a nonempty authored-order root-`Parallel` with `SFE-AUTH-BRANCH-004` `Build`/`TryBuild` parity for an empty scope, every fixed branch fiber existing at scope start, fair authored-order path-token scheduling with no live-fiber admission resource, index-order root-`ForEach` item results, `WhenAll` success/failure gating and ordered `SFE-JOIN-FAILED` causes, `WhenAllOutcomes` success/failure-only aggregation, ancestor terminal merge suppression, no automatic sibling cancellation, one parent-state replacement, valid empty-list merge, item-bound and encoded-value rejection before admission, selector commit/replay, sequential root fan-out stages with barriers, documented tagged-item flattening, and compile/reflection/compiler-defense proof that nested, branch, item, and leased builders expose no `Parallel`. Root `ForEach` guards SHALL prove effective admission is the lower of host and node-local limits; parked items release their runnable path token but retain their admitted-item slot until terminal; restart re-admits unfinished items without persisted host slots; admission follows authored item index; admitted-item dependence on pending work is not claimed to progress; and host ceiling one avoids only parent-held path-token deadlock because the parent releases before child scheduling and reacquires only for merge.

#### Scenario: One branch fails under WhenAllOutcomes
- **WHEN** fixed branches finish with mixed success and failure in arbitrary order
- **THEN** every branch reaches terminal, merge runs once with authored-order outcomes, and a following `If` observes the merged summary

#### Scenario: Durable item selector would change on replay
- **WHEN** a host fails after item snapshot commit
- **THEN** restart reuses the committed snapshot and does not evaluate the selector again

#### Scenario: Parked item and host ceiling compose
- **WHEN** a root `ForEach` item parks while the lower host/node item limit is full
- **THEN** it releases its path token but retains its admitted-item slot, later indices wait, and restart re-admits unfinished items in index order; no global-progress claim is made if admitted items depend on pending ones

### Requirement: Deadline and operation identity semantics are executable
Verification SHALL cover deadline and operation identity across the execution paths below.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Verification SHALL cover workflow deadline persistence across waits/retries/restart/continue-as-new; eager duplicate-`CompleteWithin` rejection; exact retry eligibility/exclusions; structural wait event/timeout races, losing-obligation cancellation, `WorkflowWaitTimeoutException`, and absence of timeout callbacks; fixed-codec detached mutable and replacement state; per-attempt timeout fencing and honest physical late overlap outside durable lease scopes; persistence before first dispatch of operation ID, retry-policy ordinal, absolute deadline, and in-flight state; same-coordinate crash/lost-response redispatch without budget consumption; ordinal increment only after committed eligible failure/timeout; `maxAttempts` one and two; expired-deadline replay without redispatch; stable `StepOperationId` across ambiguous policy retry/replay/competing hosts; and distinct IDs for loop, branch, item, and generation occurrences. Inside a durable lease scope, verification SHALL prove that a timed-out in-process body blocks the next policy attempt until it actually returns, whereas host-loss recovery requires proof of return, process death or an effective resource fence before redispatch of the same ordinal with the same operation ID/deadline/token/tickets while the obligation remains `AmbiguousHeld`.

#### Scenario: Late step result races retry
- **WHEN** a timed attempt reports after its deadline while a retry uses the same logical operation ID
- **THEN** attempt fencing accepts at most one valid transition and preserves monotonic attempt diagnostics

#### Scenario: Host loss redispatches one policy ordinal
- **WHEN** a host fails before dispatch, after an external effect with a lost response, or before transition commit
- **THEN** restart reuses the operation ID, attempt ordinal, and deadline; `maxAttempts = 1` permits that redispatch but no committed policy retry

#### Scenario: Committed timeout advances the policy ordinal
- **WHEN** a timeout transition commits and `maxAttempts = 2` still has budget
- **THEN** the next attempt alone uses ordinal two; physical invocations of ordinal one do not consume it

#### Scenario: Leased retry cannot overlap its prior local body
- **WHEN** a leased timed-out body remains physically active in the current process
- **THEN** a higher attempt is not admitted until that body returns, while the exact lease stays capacity-reserving and `NotConfirmable`

#### Scenario: Branch wait timeout is aggregated
- **WHEN** a branch wait times out inside a `WhenAllOutcomes` scope while another branch receives its event
- **THEN** the timeout cancels its event obligation, produces one typed failure outcome, and the ordered all-outcomes merge runs once

### Requirement: Durable lease guards prove protocol behavior
The lease suite SHALL verify the scoped acquisition and recovery protocol below.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Lease verification SHALL use only scoped `AcquireResources(ResourceLeaseRequest, body)` and cover factory invariants, static/dynamic/multi-pool unknown-name rejection through `ResourcePoolNotConfiguredException` before queue/provider mutation, selector commit/replay, atomic grants, park-only-requesting-fiber, sequential loop scopes, sibling independence, ancestry compiler/runtime defense, and the exact lifecycle `Queued -> PendingCommit -> Held -> ReviewMarked -> AmbiguousHeld -> Quarantined -> Released` with cancellation-before-grant and `LeaseLost` side paths. It SHALL prove exact release before parent resume for unambiguous exits; same `StepOperationId`, attempt ordinal, deadline, protection token, tickets, and reserved capacity across host redispatch; no overlapping in-process leased policy retry; no ambiguity erasure from a successful retry alone; and quarantine transfer before progression on ambiguous scope exit, exhaustion, cancellation, deadline, forced termination, or abandonment. It SHALL also cover confirmation precedence `ConfirmationConflict` then `AlreadyConfirmed` then `NotConfirmable` then `Released` then `TokenNotFound`, including bound-ID cross-products; immutable `IDurableResourceLeaseDiagnostics` discovery; mixed-pool per-ticket review deadlines; mark-without-time-reclaim; causal orphan/release-gap recovery; missing-ticket `LeaseLost`; queued-cancel versus reservation/activation races and stale commands; isolated restoration; contended unit conservation; FIFO admission; immutable creation-definition startup agreement after replayed resize; exact four-barrier handoff recovery; governance stream validation and append conflict; tombstone retention; typed unknown `GetAsync`/`ResizeAsync`; nonpositive resize rejection before operation binding; closed resize replay/conflict; and resize debt.

#### Scenario: Review timestamp passes
- **WHEN** an active or ambiguous owner remains beyond its review timestamp
- **THEN** the test requires an audited mark with capacity still reserved and rejects expiry-based reclaim or renewal

#### Scenario: Terminal action lacks stop proof
- **WHEN** workflow timeout, cancellation, or forced termination occurs while protected work may exist
- **THEN** verification requires exact capacity-reserving quarantine and rejects release caused by terminal status, deletion acknowledgement, or elapsed time

#### Scenario: Successful retry reaches an ambiguous lease exit
- **WHEN** a retry succeeds after the obligation entered `AmbiguousHeld` and no trusted stop/fence proof has committed
- **THEN** the test requires exact transfer to `Quarantined` before parent/merge progress and rejects direct release or restoration to `Held`

#### Scenario: Trusted stop proof is replayed
- **WHEN** a reconciler repeats one `StopConfirmationId` for the matching protection token
- **THEN** capacity releases at most once and the confirmation cannot affect another occurrence

#### Scenario: Outstanding lease has no integration label
- **WHEN** a crash occurs before the companion persists an external-work label
- **THEN** `IDurableResourceLeaseDiagnostics.EnumerateOutstandingAsync` still returns one immutable token-correlated owner/ticket projection and ordinary workflow handles expose none of those advanced facts

#### Scenario: Lease ownership facts are compared
- **WHEN** the four-stage handoff reaches active ownership or is recovered from any named barrier
- **THEN** workflow and governance facts are equal on partition, obligation, instance, generation, fiber, scope entry, protection token, ticket, pool, units, and provider generation

#### Scenario: Isolated and contended release are measured correctly
- **WHEN** exact release occurs first with no waiter/resize and then with an eligible FIFO waiter
- **THEN** the isolated case restores the prior reserved count exactly, while the contended case may transfer immediately but preserves `sum(reserved obligation units) == pool ReservedUnits`, releases the old ticket once, and assigns a distinct successor ticket

#### Scenario: Resize operation ID changes intent
- **WHEN** certification repeats one resize ID whose binding contains a stored response with the same mutation and then with another pool or capacity
- **THEN** exact replay returns the originally recorded `Applied`, changed intent returns `Conflict` with recorded/attempted facts, and the conflict mutates no state

#### Scenario: Legacy resize response is absent
- **WHEN** a supported legacy resize binding genuinely lacks its stored response
- **THEN** certification covers both the selected latest full state being that same operation's own poststate and proving its original response before returning its historical `Applied` and unavailable original responses throwing `InvalidOperationException` without append or mutation, while preserving validation precedence, known changed-intent conflicts, current reads and fresh operation IDs

#### Scenario: Host restarts after pool resize
- **WHEN** a pool is created at N, resized to M with possible debt, and the host restarts with the original creation definition N
- **THEN** startup retains current M/debt; supplying M or another value as creation capacity fails even when it equals current capacity

#### Scenario: Cancellation races every grant barrier
- **WHEN** cancellation is injected before and after queued obligation, governance reservation, workflow activation, and ownership confirmation commits
- **THEN** the serialized winner yields either zero-ticket `CancelledBeforeGrant`, exact pre-activation compensation, or proven release/quarantine, and every delayed command is an idempotent stale no-op

### Requirement: Typed DAG execution is acceptance tested
The DAG fixtures SHALL demonstrate typed execution through the supported public surface.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

`OrcaCore.Dag` and `OrcaCore.Dag.Hosting` fixtures SHALL prove resultless/resultful nodes, typed immutable run input, structural `Build` rejection of missing/duplicate `MapInput`, runtime direct-dependency-only output mapping, `DAG_INPUT_MAPPING_INVALID` before node-input commit/child start for invalid opaque mapper access, node input commit before start, child state privacy, one deterministic child instance per node occurrence, explicit registration/start/reopen/snapshot/output/cancellation results, authored ordinal/status/failure mapping, restart/duplicate-drive reattachment, dependency failure blocking, valid independent-node progression, `MaxConcurrentNodes` counting started nonterminal children including parked children, notification-driven terminal waiting, and the single versioned friend child bridge. Phase 0 SHALL verify the exact friend edge, absence of public `RunChild`/`RunChildren`, stable observable child identity, and reattachment without inventing pre-source internal record/query types. The full unified-outbox and `RootInstanceId`/`ParentInstanceId` implementation acceptance required by canonical AC-613/AC-614 SHALL remain mandatory and SHALL be verified by implementation tasks 8.4, 8.5, and 8.10 after those internal seams exist.

#### Scenario: Node maps an undeclared dependency
- **WHEN** a node projector calls `OutputOf` for a node that is not its direct dependency
- **THEN** runtime mapping evaluation fails with `DAG_INPUT_MAPPING_INVALID` before mapped-input commit or child start, dependency-blocks its dependants, and leaves independent nodes eligible

#### Scenario: Structurally incomplete node is built
- **WHEN** a DAG node has no `MapInput` or attempts to assign it twice
- **THEN** `Build` rejects the inspectable structural fault without claiming to inspect delegate code

#### Scenario: Independent DAG node and parked child are admitted
- **WHEN** an independent node maps only run input and a previously started child is parked nonterminal at the configured node cap
- **THEN** the independent mapping is valid but admission waits because the parked child continues to count against `MaxConcurrentNodes`

#### Scenario: Host fails after child start
- **WHEN** the DAG host restarts after child creation but before local acknowledgement
- **THEN** it reattaches the same node child instead of starting a duplicate

#### Scenario: Phase 0 reaches an implementation-only child seam
- **WHEN** a guard would need an internal outbox record or lineage query type that does not yet exist
- **THEN** Phase 0 proves the public/friend boundary and observable stable child reattachment, while AC-613/AC-614 remain assigned to tasks 8.4, 8.5, and 8.10 rather than fabricating a signature

### Requirement: Completion waits are notification-driven and race-free
Verification SHALL prove `WorkflowInstanceHandle<TOutput>.WaitForOutputAsync`, the `WorkflowStartResult<WorkflowInstanceHandle<TOutput>>` helper of the same name, and `DagRunHandle.WaitForTerminalAsync` observe completion without missing a registration race.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Workflow output subscribes before its first authoritative output read. A pending DAG wait attaches to a shared observation at the observed version or subscribes and rechecks. An initial terminal or integrity-fault result requires no subscription. Tests SHALL prove typed saturation after a denied initial registration or renewal and authoritatively recheck terminal and integrity-fault precedence. Ephemeral output and DAG terminal waits SHALL be verified without periodic reads. Durable workflow output verification SHALL prove the one-second refresh bound under a controlled clock after a pending read completes, including remote terminal state and suppressed hints. Terminal state committed before, during, or after notification registration SHALL be observed without a missed wakeup. Caller cancellation SHALL cancel only the local wait and SHALL NOT mutate workflow, DAG-run, or child cancellation state.

#### Scenario: Terminal commit races output and DAG wait registration
- **WHEN** terminal output or a terminal DAG snapshot commits at every register/recheck interleaving
- **THEN** each wait completes once from authoritative committed state; if the initial read sees the result or a local hint is delivered, no polling-clock advance is required

#### Scenario: Caller cancels a completion wait
- **WHEN** a caller token wins while the workflow or DAG remains nonterminal
- **THEN** the waiting call cancels locally and no runtime cancellation command or state transition is emitted

#### Scenario: Durable refresh cost and ownership
- **WHEN** independent runtime instances share a durable store, multiple callers wait, hints repeat, or a slow pending read spans timer intervals
- **THEN** controlled-clock verification counts the reads, verifies the one-second no-hint cadence per pending caller, coalesces queued signals and observes at most one outstanding read per waiter

#### Scenario: Durable waiter cleanup
- **WHEN** a wait observes remote success, terminal-without-output, deletion, cancellation, shutdown, owner disposal or a provider exception
- **THEN** verification checks the corresponding result or error and proves the waiter releases its timer and subscription without changing workflow state

### Requirement: Attempt diagnostics retain an explicit trusted-adapter boundary
`AttemptNumber` SHALL remain a public positive durable retry-policy ordinal alongside `StepOperationId`; public-surface guards SHALL retain it and documentation/fixtures SHALL forbid treating it as physical invocation count or external idempotency identity.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Provider/companion certification SHALL prove ambiguous crash/replay redispatch uses the same operation ID and ordinal, committed policy retry alone increments the ordinal, and distinct logical occurrences use distinct operation IDs. Because core cannot inspect arbitrary adapter behavior, verification SHALL record operation-ID discipline and trusted stop attestation as certified integration obligations rather than claim runtime prevention of every misuse.

#### Scenario: External-effect adapter is retried
- **WHEN** certification invokes one logical operation across timeout, policy retry, crash redispatch, replay, or competing drivers
- **THEN** the adapter key remains `StepOperationId`, `AttemptNumber` changes only after a committed policy transition, and the fixture fails if ordinal or physical call count becomes the external identity

#### Scenario: Trusted reconciler offers insufficient evidence
- **WHEN** a certification fixture attempts stop confirmation using only elapsed time, delete acknowledgement, terminal workflow status, or an infrastructure label
- **THEN** the obligation remains reserved and the integration fails certification even though the generic runtime trust seam cannot inspect infrastructure-specific proof

### Requirement: Infrastructure separation is architecture verified
Architecture and packed-consumer guards SHALL prove no OrcaCore or `OrcaCore.Dag` dependency on Kubernetes, AWS, scheduler/job application projects, or SDKs, while an outward-dependent companion scheduler can consume generic application contracts.

#### Scenario: Pure Kubernetes companion is packed
- **WHEN** a companion project uses the Kubernetes API without an AWS feature
- **THEN** Kubernetes dependencies remain in that package and no AWS or integration package enters OrcaCore closures

#### Scenario: Terminal Kubernetes report reaches the lease boundary
- **WHEN** the companion receives a terminal report after `Wait`
- **THEN** it validates payload, Job UID, operation ID, protection token, and terminality inside the lexical lease before release; invalid or unproven reports preserve ambiguity/quarantine

### Requirement: Application projections exclude routing internals
Verification SHALL prove application definitions, instance snapshots, active waits, typed root state, and typed output omit executable plans, fiber/scope identity, raw park reason, wait sequence, provider generation, branch/item-private state, running absolute workflow deadline, and active attempt ordinal/deadline/outcome.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Active wait deadlines remain authored application facts; terminal workflow timeout remains visible through status plus failure; quarantine remains a separate advanced diagnostic.

#### Scenario: Projection baseline is inspected
- **WHEN** public signature and behavior tests inspect application models
- **THEN** they expose typed authored/business facts only, while advanced diagnostics remain opt-in

### Requirement: Package consumer smoke tests guard dependency experience
Verification SHALL pack and restore clean consumers for minimal ephemeral, PostgreSQL-backed durable, SQL Server-backed durable, callback-only ingress through each shipped relational provider, application-supplied event dispatcher, DAG, provider-authoring, runtime-protocol custom-host, and optional companion integration paths.

#### Scenario: Minimal consumer builds from packages
- **WHEN** a clean project restores the documented application packages
- **THEN** the golden path compiles/runs without source-project references, advanced leaks, or optional infrastructure dependencies

### Requirement: Exact facade, event, hosting, and path-token contracts are guarded
Guards SHALL verify the declared API through compilation, reflection and execution.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Compile/reflection/behavior guards SHALL prove the exact common registry/definition/instance/event facade; four typed references and exact-reference lookups; mode-specific engine builders and application-configuration `AddWorkflow`; closed host-compatibility results and exceptions including missing dispatcher/not-registered; all seven exact role-specific hosting entry points and split options; absence of catch-all, separate hosted-service toggles, attributes, or assembly scanning; self-routing durable ingress with its exact acceptance/rejection unions; application-shaped `DispatchAsync` with its exact dispatch-result/failure values and no provider leaks; descriptor/correlation matching with ambiguous wait registration rejection; buffered reuse; and the one logical path-token model including parent release before root-only fan-out and physical late-body occupancy.

#### Scenario: Exact application facade baseline changes
- **WHEN** a contributor adds an unapproved route, management operation, hosting role, discovery path, serializer hook, provider-shaped dispatcher value, cancellation outcome, or conflicting token behavior
- **THEN** the corresponding exact-signature or behavior guard fails before source approval

### Requirement: Durable messaging is verified across every ownership boundary
Tests SHALL verify the durable messaging contract at each of the boundaries below.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Verification SHALL cover fixed-codec event descriptors, complete self-routing envelopes, the exact closed acceptance/rejection unions, `Accepted`/`Duplicate` broker-ack ownership, identity-before-target-state deduplication, direct-target/start-conflict/fanout-limit rejection without partial ownership, direct and correlation pending inboxes, atomic event/wait races, cold rehydration, callback-only start-intent handoff, exact start-or-deliver idempotency, committed provider-state fanout snapshots, per-target deduplication, durable publish/outbox atomicity, dispatcher retry/poison outcomes, and isolation of internal continuation records. In-memory development, PostgreSQL, and SQL Server providers SHALL pass the same logical certification; both relational providers' restart tests SHALL prove persistence and competing-host ownership. No test SHALL treat a returned `NoActiveWait`, later broker redelivery, polling, or a hot in-memory instance as evidence for the durable contract.

#### Scenario: Event arrives before matching wait
- **WHEN** an accepted event survives host replacement before its wait registers
- **THEN** the later wait claims it once without broker redelivery and the exported API contains no durable `NoActiveWait`

#### Scenario: Fanout host fails during materialization
- **WHEN** a crash occurs before or after the fanout target snapshot/per-target inbox commit
- **THEN** recovery observes either no accepted fanout or the same complete target set, never a partial or rediscovered set

#### Scenario: Outbox dispatch is ambiguous
- **WHEN** a dispatcher sends successfully and the host fails before marking the record dispatched
- **THEN** retry uses the same outbound `EventId`, and the dispatcher still receives no provider record or internal continuation kind

#### Scenario: Definition-less ingress package is inspected
- **WHEN** the callback-only host accepts and persists a self-routing event
- **THEN** package/runtime guards prove it has no workflow catalog, handle lookup, definition execution, external outbox dispatcher, or broker SDK dependency

### Requirement: Canonical requirements precede source implementation
Canonical specs, the capability matrix, OpenSpec deltas, tasks, status, and review artifacts SHALL describe one contract before each source slice begins. Historical reviews SHALL remain immutable; a new dated disposition SHALL supersede stale recommendations without rewriting prior evidence.

#### Scenario: Phase 0 is reviewed
- **WHEN** the retargeted expected-red guard packet is ready
- **THEN** review covers every required task 3.1 through 3.12 including all four 3.11 slices, exact expected-red/pass counts are recorded, and task 4.0 remains blocked until independent approval

### Requirement: Ephemeral native publishing assessment uses an exact public consumer matrix
The project SHALL assess the selected ephemeral application journey with an ordinary
external executable referencing candidate NuGet packages and public APIs only.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The consumer SHALL use typed definitions/handles and named DI steps, without project
references, friend access, private reflection, dynamic DLL loading or durable providers.
Each source/package identity SHALL be tested on Windows x64 and native Ubuntu
24.04 LTS x64 in three Release self-contained flavors: untrimmed JIT, fully trimmed
JIT and Native AOT. Builds and execution SHALL occur on the matching native OS and
architecture; Docker, WSL, cross-publishing alone or a different Ubuntu release
SHALL NOT substitute for the Ubuntu execution lane. Native x64 VMs are allowed
when their environment and resource allocation are recorded.

The same consumer sources, input manifest, package versions and workload SHALL be
used across flavors. A fresh isolated restore SHALL bind exact package hashes,
transitive managed dependencies, SDK/runtime/compiler versions, publish properties,
OS/toolchain and runtime native-library closure. The selected OrcaCore closure is
OrcaCore, OrcaCore.Core and OrcaCore.Engine.Ephemeral; additional application-hosting
dependencies SHALL be inventoried separately. The twelve-package distribution
inventory SHALL NOT be confused with this consumer's resolved closure.

Assessment SHALL NOT add a product API, annotation, option, role fingerprint,
dependency, friend edge, serializer replacement or broad IsAotCompatible/IsTrimmable
claim. Product remediation SHALL require its own reviewed amendment. Contract
approval authorizes preparing the consumer/lane/evidence target, not a support claim.

#### Scenario: A package-only native consumer is evaluated
- **WHEN** the assessment runs for a named OS, architecture and publish flavor
- **THEN** its exact restored packages and published artifact are identified, the artifact executes on that native host, and the result cannot be credited from dotnet run, unit tests, a project-reference app or a publish command alone

#### Scenario: Only a Linux container or cross-published executable is available
- **WHEN** native Ubuntu 24.04 x64 execution evidence is absent
- **THEN** that required platform remains BlockedEnvironment or NotRun, never qualified or silently replaced

### Requirement: AOT and trimming findings remain explicit and non-promissory
Every discovery and final build/publish diagnostic SHALL be retained and accounted
by platform/flavor, diagnostic code, emitting assembly/member/location, message,
occurrence count and exact package/source identity.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Assembly-summary diagnostics
SHALL be expanded with detailed dependency warnings; compiler, trimmer, AOT,
linker and native-tool errors SHALL remain distinguishable. Static source risks
SHALL NOT be presented as observed warning IDs or measured compatibility results.

Each finding SHALL be Corrected with a final rerun proving its absence,
Unsupported with affected scenario cells, or an explicitly justified LocalRequirement
with exact bounded scope, evidence and limitations. Unclassified findings,
unexpected diagnostics or changed counts SHALL fail the assessment consistency gate.
Blanket suppression, whole-product rooting, unchecked runtime-feature switches,
replacement codecs and private bridges SHALL NOT manufacture a compatible result.
Ordinary library warnings-as-errors policy SHALL remain intact; a separate consumer
diagnostic-capture invocation MAY retain nonfatal warnings without hiding them.

The report SHALL distinguish Passed/FailedBehavior/PublishFailed/BlockedUpstream
scenario cells and AssessedCompatible/AssessedConditional/AssessedUnsupported/
BlockedEnvironment/NotRun platform-flavor outcomes. Only fully executed passing
required scenarios with no unsupported or unclassified finding SHALL qualify the
exact cell, with any LocalRequirement stated as a condition. Environment failure,
a broken untrimmed-JIT control or unexpected behavior SHALL fail the lane. A
consistently reproduced unsupported deployment MAY pass the assessment-record gate
while its compatibility result remains unsupported. No result SHALL imply library-
wide, other-type, other-RID or other-version compatibility. Independent final review
SHALL approve the interpretation before publication.

The six base cells SHALL leave JsonSerializerIsReflectionEnabledByDefault unset.
Every trimmed/AOT base artifact SHALL be executed first with SDK defaults, recording
its effective JsonSerializer.IsReflectionEnabledByDefault value, phase, exact
exception/inner-exception types and messages, and public error code/diagnostics.
A definition rejection SHALL NOT be relabeled a codec failure merely because JSON
metadata resolution caused it. Publish failure SHALL retain its own actual cause.

Four additional diagnostic cells (trimmed and AOT on each OS) SHALL explicitly set
JsonSerializerIsReflectionEnabledByDefault=true. They SHALL retain separate artifact,
property and result identities and SHALL NOT replace or repair the default cells.
The switch is a candidate LocalRequirement, with all IL2026/IL3050 and other findings
individually accounted for. These extra cells SHALL be at most AssessedConditional
if every required scenario passes; unsupported or blocked cells remain so. No
product JSON options, TypeInfoResolver, codec hook or broad suppression is added.
Extra-cell measurements SHALL keep that condition and never imply default support.

#### Scenario: SDK-default JSON metadata resolution rejects a declared type
- **WHEN** a default trimmed/AOT executable fails before the first accepted workflow
- **THEN** its exact public rejection and exception chain are retained, later cases name that causal boundary, and separate switch-enabled discovery cannot turn this default cell green

#### Scenario: A switch-enabled diagnostic cell reaches later runtime paths
- **WHEN** the explicitly labelled extra artifact runs with JSON reflection enabled
- **THEN** later facade/generic/codec behavior and available measurements are recorded under that extra identity, with at most a conditional conclusion and every diagnostic classified

#### Scenario: Native publication fails at the fixed codec
- **WHEN** a reproducible diagnostic or runtime failure prevents a required native journey
- **THEN** the report preserves the failure and marks downstream native cases BlockedUpstream rather than Passed, while a green record-validation job makes no native-support claim

#### Scenario: A previously classified diagnostic changes
- **WHEN** a new code, location, message identity or occurrence count appears
- **THEN** the consistency gate fails until the actual finding is individually classified and reviewed; a broad NoWarn list cannot absorb it

### Requirement: Published compatibility evidence executes the selected ephemeral scenarios
The published artifacts SHALL execute the sixteen scenarios AOT-01 through AOT-16
in assess-ephemeral-native-aot's task-2-consumer-protocol-2026-10-21.md, covering typed registration,
reference and value payloads, named DI construction, detached state/output, local
output-wait cancellation, workflow cancellation, physical shutdown ownership,
retry identity/attempts, bounded root Parallel and ForEach behavior, and fixed-codec
registration/runtime failures.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Each platform/flavor SHALL report all scenario IDs;
unreachable scenarios SHALL record the causal failure and SHALL NOT disappear.
Both untrimmed-JIT controls SHALL pass every scenario before native comparisons
are accepted. A missing required native platform prevents a complete assessment.

The nonreplaceable orcacore-json-v1 policy, declared-type/graph validation,
strong-value behavior, byte limits, detachment and established public failure
outcomes SHALL remain unchanged. App-owned JSON source generation MAY format the
assessment report; it SHALL NOT be credited as configuring the engine's private
codec. Required work SHALL use barriers/notifications and honor physical settlement;
local wait cancellation or logical terminal status SHALL NOT prove workflow stop.
DI providers/scopes/dependencies SHALL remain alive on Incomplete and be disposed
only after Completed and the owner's remaining hosted stops.

#### Scenario: A named step retries and bounded work completes
- **WHEN** the published executable exercises retry, Parallel and ForEach cases
- **THEN** public results, attempt coordinates, ordering and admission barriers meet the same approved semantics in each executable flavor without an internal helper or lambda-step substitute

#### Scenario: A value violates the fixed codec
- **WHEN** the published executable supplies an unsupported declared graph or a runtime cyclic/oversized value
- **THEN** the same public boundary and failure classification as the JIT control is observed, with no partial success or alternate serializer

#### Scenario: A body outlives a shutdown observation
- **WHEN** the noncooperative published case first returns Incomplete
- **THEN** the real dependency owner remains alive until the released body physically settles and a later observation returns Completed

### Requirement: Native publishing measurements preserve comparable runtime and ownership conditions
For each executable platform/flavor the assessment SHALL record artifact size and
dependency closure, external process-launch-to-ready elapsed time, total process
CPU time, peak and quiescent process memory, and explicitly named managed-heap
observations.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Measurements SHALL use identical package/source/input identities and
the same machine allocation with isolated processes, a fixed workload, three
warm-up executions excluded from summaries followed by twenty recorded executions per flavor,
and interleaved flavor order. Warm-up outcomes SHALL still be retained. Raw samples,
units, sample/GC phase, host resources, runtime settings, run order and all failed
or censored samples SHALL be retained; medians/ranges SHALL name their denominators.
Fresh-process startup SHALL NOT be called cold-file-cache startup without such control.

CPU SHALL mean user plus kernel process CPU, not wall time or an unlabeled percent.
Windows private commit, Linux private resident bytes and RSS/working set SHALL use
their platform-specific names and SHALL NOT be equated. GC.GetTotalMemory(false)
SHALL be labeled an estimate; HeapSizeBytes SHALL be labeled last-collection heap
size with collection counts, not current process memory. Forced GC SHALL NOT be
introduced to make a headline comparison. Unsupported or unexecutable cells SHALL
report unavailable measurements with the causal reason, never invented zeroes.
The protocol SHALL impose no performance or memory ceiling or cross-machine ranking.

#### Scenario: AOT cannot produce an executable
- **WHEN** publication fails for a reproducibly unsupported cell
- **THEN** its startup/CPU/memory values are unavailable with that reason, while valid JIT controls and dependency/diagnostic evidence remain reportable

#### Scenario: JIT and AOT measurements are compared
- **WHEN** both exact artifacts execute on the same required platform
- **THEN** the report identifies equivalent workloads and every raw sample, separates process memory from managed-heap estimates, and makes no unsupported cold-cache or universal performance claim

### Requirement: Ephemeral native support requires six successful native cells
Issue #13 support SHALL require external PackageReference-only candidate consumers executing self-contained untrimmed JIT, full-trim JIT and Native AOT on native Windows Server 2025 win-x64 and Ubuntu 24.04 linux-x64 under .NET 10.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Trimmed/AOT artifacts SHALL assert SDK-default disabled JSON reflection. Every AOT-01–16 scenario from the immutable issue #3 task-2 protocol SHALL retain its assertions and succeed, with NS-01–12 metadata/bootstrap/parity/closed-dispatch cases and mandatory F1/P3 subcases from the R1 protocol added. F1 root/nested omitted/present shapes SHALL be expected negative assertions in every Generated-mode cell, with unconfigured legacy JIT as the separate value-fidelity control. The legacy omitted zero SHALL reject at the value boundary and present seven SHALL round-trip. An ordinary settable member with the same omission and initializer SHALL reject unstable zero and retain seven in both modes. All original AOT-01–16 assertions SHALL still pass. P3 SHALL include rejection/retry controls for the baked enum policy and handwritten renamed-property context. Generated JIT and unconfigured legacy JIT SHALL be controls. Candidate source/package/harness hashes, commands, environment and outcomes SHALL bind the evidence. Cross-publication, WSL/containers, a successful publish, a skipped/blocked case or Unsupported result SHALL NOT complete this support issue. Missing native execution SHALL keep the target incomplete. Under the explicitly approved 2026-10-27 bounded public recipe, NS-10 SHALL execute typed inbound construction/materialization, typed StepResult.WaitForEvent parking and physical cancellation/join, timer delay/retry, transient-pool acquisition/grant, root Parallel and bounded ForEach. Live event delivery/resumption and outgoing publishing are not exported by the selected ephemeral packages and SHALL receive no native support credit. Their existing internal engine tests SHALL remain regression evidence and SHALL NOT substitute for public-package native execution; a future public capability and its qualification require a separately reviewed contract. Native NS-07/08/11 SHALL prove public materialization rejection and retained-instance state without claiming a nonexistent public delivery path.

#### Scenario: Native publication succeeds but one workflow fails
- **WHEN** a published artifact cannot execute any required positive journey or expected negative behavior
- **THEN** support qualification fails, the exact failure remains recorded and no support claim is published for that cell

#### Scenario: New evidence supersedes an earlier unsupported version
- **WHEN** the new candidate passes every required cell and receives independent approval
- **THEN** the claim names the qualified source/package/profile and preserves issue #3's original unsupported records and old released-version wording as dated history

#### Scenario: The converter catalogue amendment is qualified through public packages
- **WHEN** the approved 2026-10-25 converter catalogue amendment is implemented
- **THEN** all six cells and the legacy JIT control retain every original AOT assertion and each NS assertion with the updated omission-control outcomes specified above and additionally pass NS-02d/NS-06g–h from the amendment: ordinary external strong-value DTO generation, the complete eleven-type root/nested/collection byte/value/fingerprint corpus, unsupported direct-factory requests and explicit-converter rejection/retry; SYSLIB1220/SYSLIB1030 or any newly reached supported-path diagnostic cannot be hidden by a root omission, suppression, private bridge or reflection switch

#### Scenario: The public-only native recipe does not imply new event capabilities
- **WHEN** all six cells exercise the approved bounded public recipe
- **THEN** the record and any eventual claim explicitly exclude live event delivery/resumption and outgoing publishing, retain every original AOT assertion and NS group, and credit only typed public value/parking, timer/retry/pool and composition operations; no private bridge, durable dependency or unapproved export may fill the excluded boundary

### Requirement: Native support diagnostics and public transitions remain truthful
The implementation target SHALL enumerate every generator/trim/AOT diagnostic individually, remediate OrcaCore-attributable warnings on supported paths and reject unexpected or unclassified findings.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Third-party/toolchain findings SHALL require exact supported-path safety and independent approval. Blanket suppressions, private or whole-assembly rooting and reflection-enabling switches SHALL NOT establish compatibility. API/compile/package baselines SHALL change together with their source after contract approval. Package-wide IsAotCompatible/IsTrimmable metadata or extra public annotations SHALL require a reviewed whole-exposed-surface assessment and catalogue amendment; selected journey success alone SHALL NOT justify them. The approved method-scoped StepExecutionThrottle.For<TStep> annotation SHALL be proved over its entire capacity/type-validation surface, including inherited IStep contracts and invalid types/capacities, with IL2090 resolved and no broader package badge. Required CI paths SHALL remain green, and ordinary dotnet test evidence SHALL NOT be replaced by direct-runner-only evidence. Owned temporary/cache/build output SHALL be removed after retaining compact validation evidence.

#### Scenario: A downstream warning remains after first-error remediation
- **WHEN** a newly reachable codec, delegate, generic, event or failure path emits a diagnostic
- **THEN** qualification requires its individual disposition and supported-path remedy rather than accepting the old assessment baseline or suppressing the category

#### Scenario: Only selected ephemeral packages have native evidence
- **WHEN** documentation or package metadata describes compatibility
- **THEN** it states the exact finite native recipe and closure without claiming durable/DAG/provider or twelve-package compatibility

#### Scenario: The throttle metadata amendment is qualified through public packages
- **WHEN** the approved 2026-10-26 throttle metadata amendment is implemented
- **THEN** NS-09a verifies valid and inherited named steps, annotated generic callers, invalid type and capacity order in JIT, full trimming and Native AOT, with exact public annotation/body/baseline agreement and no IL2090 suppression; the six-cell native host qualification remains mandatory

### Requirement: Ephemeral original failures and settlement are behavior verified
The owning tests SHALL exercise the exact public original-exception identity and
passive settlement contracts with behavior-first controls.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

They SHALL cover both
retention-off and bounded-count modes, barriers for failure/terminal/physical
settlement separation, single and multiple observers, local cancellation and
Closed/Stopping/Completed/owner-disposal races. No polling or sleep-based timing
assertion SHALL substitute for explicit synchronization. No existing ownership,
retirement, shutdown, retry or branch/item assertions SHALL be weakened.

Tests SHALL cover thrown/returned step errors, non-OrcaCore and OrcaCore codes,
user-thrown invocation wrappers, final retries with equal type/message values,
late timeout exceptions, true aggregates with no live inner, recovered outcomes,
retirement weak-reference release with caller references dropped and durable
unsupported/unchanged behavior. A deterministic thrown non-OrcaCore durable-step
witness SHALL preserve base 0a8e375 persisted failure bytes exactly, through the
InMemory durable implementation and shared provider certification (including the
real PostgreSQL and SQL Server lanes). The witness SHALL compare actual stored
failure bytes, not merely a facade projection with the type field omitted.
Codec controls SHALL prove exact legacy bytes,
new version-2 bytes and malformed/duplicate/version/type/provenance negatives in
legacy JIT and generated-metadata modes, without serializer hooks or blanket
suppressions. Runtime baselines SHALL be updated with source only.

A fresh public-package consumer SHALL cover the resource-release recipe, resultless
and inherited resultful settlement methods, durable NotSupportedException and
detached type inspection. The unchanged issue #13 journeys and every required
native group/subcase SHALL remain, with added failure/settlement witnesses across
six native Windows Server 2025/Ubuntu 24.04 cells. Required hosted validation pushes
remain separately authorized. A successful native claim SHALL verify actual six
completed jobs, the aggregate, exact source/feed identities and each diagnostic.
Each native cell SHALL assert the captured ExceptionType text equals its JIT
control for the same thrown and returned error types; preserved names SHALL be
demonstrated rather than assumed under trimming or AOT.

#### Scenario: A release consumer owns a file-like resource
- **WHEN** output waiting reports timeout while an explicitly blocked step still uses an application-owned resource
- **THEN** the consumer retains it until settlement success, then releases it exactly once, and cannot treat output completion or an unaccepted start as proof

#### Scenario: Native qualification omits the new path
- **WHEN** a source target omits a failure/type/settlement witness, skips a native job, changes diagnostics without classification or uses a different package feed
- **THEN** qualification fails and neither a semantic approval nor a new native-support claim is inferred

### Requirement: Runtime concurrency and identity invariants have adversarial coverage
Executable tests SHALL force checkpoint/tail interleavings, position-only competing writes, stable unreconciled tails, conflicting quarantine appends and rearm without repair.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Real PostgreSQL and retained SQL Server certification SHALL cover position-fact round-trip, checkpoint lineage replacement/null clearing, and two independently constructed stores/runtimes sharing one database/schema. At least both yield and fiber-failure fencing and both checkpoint/tail publication interleavings SHALL be exercised. Same-store unit races SHALL NOT be credited as independent-store or separate-process qualification.

Ephemeral tests SHALL cover result observation before, at and after the absolute deadline; early or delayed timer delivery; winner election before notification publication; wrapper failure before observation; root/branch/item execution; and physical ownership until losing work settles. Identity tests SHALL cover delimiter injection, null/absent/literal outcomes, accepted Unicode code units, culture-independent schema ordering, and equivalent/conflicting normalized host profiles including every behavior-affecting option. Tests SHALL use deterministic coordination or controlled clocks rather than timing sleeps.

Evidence SHALL name the tested commit/tree, compiled test scope, actual outcomes and qualification limits. Position-event counts, serialized bytes and commit boundaries SHALL be measured for a long loop at small/default driver budgets. Fresh-store correctness SHALL NOT imply migration, mixed-version rollout, physical storage scaling or unsupported product qualification.

#### Scenario: A provider passes ordinary append tests
- **WHEN** the additive position fact and coherent-load fix are qualified for a provider
- **THEN** certification also executes the named independent-store fencing, lineage and publication races rather than inferring them from ordinary append success

#### Scenario: A late attempt finishes after its deadline
- **WHEN** a controlled test delivers the result, wrapper failure or timer in either order around the deadline
- **THEN** the elected winner remains stable and late work retains physical ownership until settlement without publishing state or a replacement failure

### Requirement: Shared codec fidelity is exercised at application boundaries
Executable coverage SHALL exercise the shared codec, durable workflow input, ephemeral detached state, DAG run and mapped input, public event construction and compatible and incompatible DAG reopen.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Controls SHALL include writable, init-only and constructor-bound values, a nonbinding private setter, constructor-induced changes, ordered nested collections, declared nulls and polymorphic values. Generated and reflection metadata SHALL exercise both admission and rejection. Tests SHALL check failure ownership and observable admission or commit effects, alongside exact bytes for supported values.

#### Scenario: A previously silent value change crosses an engine boundary
- **WHEN** a test submits a value representing 17 whose detached representation would contain zero
- **THEN** it observes explicit rejection or the owning runtime failure and verifies that zero was never accepted as that submitted value

### Requirement: DAG observer bounds have executable qualification

Verification SHALL exercise atomic final-slot admission across two independent stores, live
renewal at the limit, expiry and new admission, isolation between runs, and the existing cursor,
claim and append races on each retained provider.

#### Scenario: Contract checks across all cases
- **WHEN** evaluating acceptance evidence against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Hosted tests SHALL prove that simultaneous
waiters at one host and version share a subscription, that individual cancellation preserves
other waiters, and that last-caller cleanup cannot remove a new observation. A controlled clock
SHALL force a shared lease expiry, replacement admission and denied renewal with both caller roles
attached. Verification SHALL
force internal child progress during capacity exhaustion and preserve public notification-only
waiting. Cleanup tests SHALL quantify expired work and prove progress past poison and active claims.

#### Scenario: Candidate measurement reaches the configured limit
- **WHEN** candidate append and terminal recheck cost are measured at 64 subscriptions and at an observer-free control
- **THEN** independent cohorts report latency, subscription work, notification backlog and relevant expiry state separately for each provider

### Requirement: Execution ownership has adversarial evidence across modes
Verification SHALL cover a common decision model, public application traces in both engines, local development-store contention and independent worker processes on PostgreSQL and SQL Server. Each claim SHALL list its source revision, test inputs, executed cases and limits. Models and skipped or compiled-out tests SHALL NOT establish provider behavior. Plans SHALL specify fairness, responsive clocks, available storage, compatible workers and required external evidence as progress assumptions.

#### Scenario: Duplicate wake under one healthy owner
- **WHEN** a healthy one-attempt step is held across multiple pump cycles and then succeeds or fails, including a synchronous prefix
- **THEN** tests SHALL assert one entry and one correct committed result, no false poison, prompt unrelated progress and no attempt advance without a committed retry

#### Scenario: Old and new owners have the same stream version
- **WHEN** the former process loses authority with an append in transit, the successor acquires without changing the version and the old process resumes
- **THEN** each relational provider SHALL demonstrate stale rejection for mutation, governance, renewal and release and separately the opposite schedule where a previous commit survives takeover
- **AND** a separate same-boot reacquisition fixture SHALL hold all other predicates current, admit the stale write only with the epoch check removed and reject it with the check intact

#### Scenario: Control, timeout and recovery interact
- **WHEN** exercising remote cancellation, termination, early and late wakes, blocked physical work, takeover and lost responses
- **THEN** tests SHALL measure election, dispatch, token delivery, physical return, retained capacity, exact release or quarantine and terminal observation independently
- **AND** tests SHALL inject loss on both sides of admission, effect, result commit, acknowledgement, resource disposition and publication and check the same logical identity on restart

#### Scenario: Backpressure and drain interrupt dispatch
- **WHEN** a mailbox saturates, an ephemeral timer rearms during retirement or a durable batch fails or stops
- **THEN** controls and physical returns SHALL remain serviceable, stale claims SHALL fail, accepted work SHALL retain a path to progress and no shutdown SHALL assert unproven settlement

#### Scenario: Independent workers lose contact
- **WHEN** exercising each relational provider with a paused worker, a killed worker and live rollback, including during a held database lock and after an expiry rejection followed by clock rollback
- **THEN** tests SHALL distinguish logical authority, recorded activity, receipt, confirmed death and external submission, including a late duplicate receipt after terminal publication
- **AND** the explicit protected-step fixtures SHALL separate actual return from delayed submission on both providers without waiting for terminal cancellation to unblock a live step

#### Scenario: Cold governance and advanced ports contend
- **WHEN** two hosts race stop and deadline with multi-instance release or resize in both orders
- **THEN** tests SHALL show FIFO and full reservation recovery, including a control in which omitting both waiter control revision and outstanding intent admits a reservation that the intact gate rejects
- **AND** distinct tests SHALL reject mismatched partition configuration and same-worker legacy unfenced claim writes

#### Scenario: Ownership is qualified for deployment
- **WHEN** an adapter is proposed for release
- **THEN** evidence SHALL include a fresh-schema and incompatible-writer drill, clock and process failure, restoration with isolated writers, unrelated-key progress, idle and hot-key load, renewal cost, cancellation latency and measured failover against the reviewed baseline

### Requirement: Protected execution tests distinguish placement from effect certainty

Verification SHALL vary worker placement independently of physical entry, return, external effect, scope shape and interruption point. Tests SHALL observe committed ordering and exact ticket conservation with deterministic controls. A terminal status, a final pool count or a timeout alone SHALL NOT constitute proof of ordering.

#### Scenario: Same business result with different external evidence

- **WHEN** one synthetic posting rolls back and another commits before losing its acknowledgement, each retried locally and after handoff
- **THEN** tests SHALL compare lease disposition for equivalent evidence across both workers, verify one business receipt and conserved balances, and reject release based only on a successful retry
- **AND** healthy work with verified cleanup SHALL drain without trusted stop intervention while unresolved work retains its units.

#### Scenario: Protected result visibility is probed under contention

- **WHEN** release is blocked, a competing owner resumes, or a crash separates intent, receipt and publication
- **THEN** tests SHALL inspect intermediate workflow and governance versions, authoritative ticket identities, admission slots and dependent outcomes
- **AND** controls SHALL fail on premature publication, valid work quarantined solely on migration, overlapping protected execution, late quarantine, partial receipt acceptance or double release.

#### Scenario: Recovery distinguishes the previous release from the next acquisition

- **WHEN** a detached child returns, a single-path sibling can progress and a parent attempts a fresh acquisition
- **THEN** tests SHALL distinguish ordinary continuation from dependent admission, prove no premature enqueue, cover both joins and reject rollover while obligations survive
- **AND** they SHALL verify takeover during blocked repair, confirmation before and after waiter registration, immediate FIFO transfer, conditional progress, old writer rejection and restored evidence.

#### Scenario: Different interruptions require different recovery evidence

- **WHEN** testing interrupted protected work
- **THEN** tests SHALL distinguish uninterrupted single entry from authorized non-overlapping retry of the same operation with one business receipt, and a completed step from an outstanding external job
- **AND** tests SHALL compare deadline races on local and root failures, one and multiple failures in reverse completion order under both joins, independent slot reuse after takeover and DAG node accounting
- **AND** tests SHALL cover competing confirmation IDs and tokens, loss before and after acceptance, automatic recovery after a pre-write outage, permanent contradictions and restores on either side of release with late old-store evidence.

#### Scenario: Identical failure signals need independent evidence

- **WHEN** a clean rejection and an uncertain submission have the same step result
- **THEN** verification SHALL include the unmodified predecessor inputs, the conservative unverified behavior and a production-equivalent trusted proof path
- **AND** it SHALL reject forged, substituted and partial attestations, and require ordinary release for proven clean work without stopping or confirming it manually.

#### Scenario: Ordinary qualification and endurance have distinct scope

- **WHEN** validating this change before release candidate qualification
- **THEN** verification SHALL use bounded model, integration, recovery and load cases
- **AND** twelve-hour endurance campaigns SHALL run only during release candidate qualification.

### Requirement: Storage qualification distinguishes independence from exclusion

Provider verification SHALL compare disjoint progress, same-key conflicts, retained history growth, scheduling pressure, recovery and cutover using reproducible workload definitions, controlled transaction barriers and actual supported storage. It SHALL publish failures by phase, observed bounds and variability, physical work and final integrity alongside timing. A development or reduced storage experiment SHALL NOT qualify another provider, scale envelope, conversion or release.

#### Scenario: Server contention is reproduced

- **WHEN** certifying PostgreSQL or experimental SQL Server
- **THEN** two independent sessions in one logical store exercise existing and absent keys, identical and conflicting starts, authority transfer, cancellation, timer expiry, locked and incompatible prefixes, independent progress, crash recovery and stale settlement under finite budgets

#### Scenario: Retention and traffic grow independently

- **WHEN** varying unrelated retained streams, active history depth, eligible backlog and same-key skew separately
- **THEN** evidence distinguishes admission, execution, output and settlement, records timeouts, waits, reads, writes, payload volume and latency distributions, and checks committed identities, order, final counts, attempts, wakes and outstanding obligations

#### Scenario: A server format is replaced

- **WHEN** validating SQL Server conversion with populated data
- **THEN** real-store tests cover clean activation, interruptions, damaged and unsupported sources, old-writer rejection, conflicting late evidence, restart before and after acceptance, missing DAG suffixes, changed projections, missing receipts, stale direct capabilities under clock rollback, typed maintenance inventory and independently verified preservation of protected and delivery obligations

#### Scenario: A local deployment is compared

- **WHEN** using an InMemory comparison or later qualifying an approved single-owner file provider
- **THEN** the comparison reports the actual ownership boundary, uses the same logical outcome assertions, and requires real-file owner exclusion, bounded queue progress and process-death recovery for any file-provider claim

### Requirement: PostgreSQL workflow optimizations qualify native plans against real decisions

Before enabling an optimized PostgreSQL write or selector, qualification SHALL compare real provider operations and affected Durable and DAG paths under matched versions, deployments, durability and inputs. It SHALL demonstrate equivalent decisions under faults and contention, report latency, resource use and failures per path and keep the existing path unless predeclared gain and regression criteria are met.

#### Scenario: A conditional write contends or loses its reply

- **WHEN** concurrent PostgreSQL clients submit identical and incompatible starts or append across a takeover, control change, deadline, rollback or interrupted commit response
- **THEN** qualification demonstrates the defined result or reconciliation for each caller, exact identity and binding, no duplicate or partial effects, stale-owner rejection and recovery from durable evidence after reopening

#### Scenario: Query plans encounter different work distributions

- **WHEN** qualifying a PostgreSQL selector on sparse, skewed, mixed and inactive streams with locked, delayed, incompatible and expiring work
- **THEN** the evidence verifies eligible heads, fair extras, live sibling exclusion, per-attempt settlement and wake recovery across competing selectors and compares actual plan work and tail latency including plan reuse under changed distributions

#### Scenario: A fast sample conceals a regression

- **WHEN** small and large payloads, different client placements or concurrent workers produce conflicting PostgreSQL results
- **THEN** report the results separately against predeclared limits including handle, output and settlement latency and withhold the affected optimization when evidence is inconclusive or any required limit fails

### Requirement: SQL Server workflow optimizations qualify protected operations under contention

Before enabling an optimized SQL Server write, transport or selector, qualification SHALL compare the experimental provider and affected Durable and DAG paths at matched durability, deployment, isolation and operation budgets. It SHALL demonstrate equivalent activation, fencing, recovery and delivery and retain the current path unless predeclared gain, correctness and regression criteria are met.

#### Scenario: Admission or authority operations are combined

- **WHEN** a store is missing, incompatible, restored or rotated, or a reservation blocks, fails, times out or is cancelled during a SQL Server operation
- **THEN** verification proves the applicable failure or reconciliation outcome, no unauthorized effects, bounded waits, independent progress on disjoint keys and successful reuse of a clean pooled session after failure

#### Scenario: A writer waits across an ownership change

- **WHEN** a SQL Server writer races same-key creation, cancellation, deadline expiry, takeover or a lost commit response
- **THEN** qualification verifies a fresh time and authority decision after waits, exact accepted keys, no duplicate effects, stale-owner rejection and preserved recovery evidence after reopening

#### Scenario: A faster SQL Server path moves work into another phase

- **WHEN** payload size, client placement, history, queue skew, competing selectors or shutdown changes the apparent gain
- **THEN** evidence distinguishes client commands, server work, acknowledgement, handle return, output and final persisted settlement and retains every timeout, stale disposition and unresolved attempt in the adoption decision

### Requirement: Ordinary execution policies ship with evidence for every supported scope
Release qualification SHALL include consumer-built examples for each built-in policy and an advanced implementation, contract and fault tests, stock protected controls, bounded diagnostics and provider-specific endurance results. Evidence SHALL distinguish physical overlap, valid grants, executions, SQL effects, start charges, waiting and recovery. The support matrix SHALL exclude unqualified combinations.

#### Scenario: Reconcile an overloaded dependency
- **WHEN** a sample runs a 10,000-job backlog, class contention or shared and per-lane quotas
- **THEN** it verifies its advertised boundaries, reconciles downstream outcomes and drains all recoverable waits and grants with no hidden policy bypass

#### Scenario: Compare ordinary and protected recovery
- **WHEN** the two-host invoice and three-host failed-posting workloads are replayed
- **THEN** expected receipts, balances, retry identities and final capacity are checked separately for each contract
- **AND** ordinary success cannot change #77 status, remove protected assertions or stand in for trusted evidence

#### Scenario: Protected rollback remains uncertain
- **WHEN** two hosts retry without trusted proof and a successor needs the same two tickets
- **THEN** the mandatory negative control verifies quarantine of both original tickets, no successor entry, independent settlement, exact peer confirmation, idempotent repeat and complete drain
- **AND** the unattended reader, verified-stop, historical raw and ordinary workloads have separate results. Neither ordinary expiry nor successful retry supplies protected evidence

#### Scenario: Cancellation while waiting and after replacement
- **WHEN** a restart exposes an accepted cancellation before terminal publication
- **THEN** verify terminal cancellation within the existing bound, one request and one terminal event, preserved work counts and no orphaned ordinary wait or duplicate charge

#### Scenario: Provider release decision
- **WHEN** a provider is proposed for a support tier
- **THEN** the exact packages have reproducible atomicity, failure-injection, cancellation, fairness, clock, shutdown, overhead and endurance evidence for that tier
- **AND** test-only shared memory and exploratory PostgreSQL results cannot qualify SQL Server

### Requirement: Provider certification distinguishes outbox states from mark outcomes

Provider certification SHALL exercise MarkAsync against independent outcome expectations for all supported providers. It SHALL compare caller results, observable effects and retained state, including recovery. A test that only checks the returned Boolean or reuses the implementation predicate as its oracle SHALL NOT qualify.

#### Scenario: All record shapes and target values

- **WHEN** testing ordinary custom records, continuations, DAG work and workflow events without identity or with identity before and after send entry
- **THEN** cover every declared enum value, negative and high undefined values, permitted outcomes and invalid assignments on fresh handles
- **AND** compare the original claim, a second settlement, subsequent selection, retry and poison evidence, and the required dispatch or wake effects

#### Scenario: Direct requests and redrive grants

- **WHEN** checking generation zero without a grant and a redriven publication with current and superseded handles
- **THEN** prove that eligible direct calls still succeed and that a supplied obsolete incarnation is fenced
- **AND** require matching writer, destination and incarnation for redrive, separately covering an absent grant, each mismatch and an earlier-generation attempt

#### Scenario: Authority changes at commit

- **WHEN** a caller submits a zero, stale or superseded attempt, or an applicable worker, destination or incarnation check fails
- **THEN** verify that neither an otherwise valid nor an invalid target bypasses the existing fence
- **AND** on each database prove a live settlement is blocked, let the real database clock cross expiry under lock and commit retirement before injecting clock rollback
- **AND** verify the old handle cannot settle and a successor can progress after either a valid or invalid request

#### Scenario: An earlier state or the reply is unavailable

- **WHEN** the caller loses a settlement response or a worker reopens a store containing invalid historical rows
- **THEN** verify evidence after independent PostgreSQL and SQL Server reopen and after InMemory service reconstruction over the same backing store
- **AND** show one legal settlement per handle, no invented evidence or automatic replay of unknown rows and continued progress of unrelated eligible records

#### Scenario: Cleanup protects evidence without starving peers

- **WHEN** retained fixtures include undefined instance rows and unknown addressed notices beside healthy records
- **THEN** test inspection, archive, purge after an earlier clean inspection, unsubscribe and expiry pruning on every provider
- **AND** verify exact evidence and affected siblings survive, the expired subscription is inactive, unrelated cleanup progresses across bounded pages and eligible pruning resumes after reconciliation

#### Scenario: A provider loses its check

- **WHEN** a negative control permits Claimed or an unknown value for just one provider path
- **THEN** an independent case detects the affected kind and fails on that provider even if all built-in pump calls use permitted targets

### Requirement: Internal lifecycle rules have independent executable transition coverage

Each migrated lifecycle SHALL have a reviewed expectation matrix independent of its implementation. Qualification SHALL cover every declared state and signal pair, each distinct guard outcome, overlapping guards, unknown values and a negative control. It SHALL compare checks, applied decisions and observable effects across the relevant live and recovery paths.

#### Scenario: The rule set evolves

- **WHEN** a state, signal, guard or applying path is added or changed
- **THEN** verification SHALL detect unclassified combinations, conflicting outcomes and bypasses of the owning decision
- **AND** an injected illegal edge or omitted required guard SHALL fail a named independent assertion

#### Scenario: A query is repeated and later applied

- **WHEN** permission is queried repeatedly against the same facts and the operation is then applied under unchanged valid authority
- **THEN** verification SHALL show deterministic agreement, including the exact target or non-mutating disposition, and no query-induced write, I/O, callback, telemetry or additional store operation

#### Scenario: Engines observe equivalent workflow decisions

- **WHEN** Ephemeral and Durable execute equivalent workflows with waits, cancellation, deadline races and late signals
- **THEN** tests SHALL compare the common lifecycle semantics while preserving mode-specific diagnostics and recovery guarantees
- **AND** replay SHALL NOT execute business callbacks or regenerate external effects

#### Scenario: Authority changes between check and commit

- **WHEN** competing owners, delayed release evidence or reclaimed outbox attempts invalidate a decision on InMemory, PostgreSQL or SQL Server
- **THEN** deterministic schedules SHALL demonstrate rejection or revalidation without corrupting the winner, its receipts, successor work or terminal status
- **AND** tests SHALL verify recovery in a surviving InMemory store and after an independent process reopens each database
