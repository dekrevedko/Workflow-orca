## MODIFIED Requirements

### Requirement: Definitions compile to stable executable plans
The system SHALL compile every accepted workflow definition into an immutable executable plan before registration. The plan SHALL contain stable instruction, scope, branch, and merge identities plus a deterministic structural fingerprint covering only inspectable authored structure and fixed codec format. Compiler format, workflow mode, definition identity/version, and compiler options SHALL remain separate bindings and SHALL NOT contribute to that fingerprint.

#### Scenario: Same version has different executable structure
- **WHEN** a definition identifier and version are registered with a structural fingerprint different from the previously registered fingerprint
- **THEN** registration fails explicitly instead of replacing the executable plan used by existing instances

### Requirement: A fiber advances one linear instruction position
The runtime SHALL represent each active execution path as a fiber with one current instruction position, one lifecycle state, one owning scope, and fiber-local execution data. The interpreter SHALL advance only the selected fiber during a fiber quantum. Reaching the runtime-owned internal-instruction budget MAY end and requeue the quantum without exposing an authored `Yield`.

#### Scenario: Internal instruction budget ends a quantum
- **WHEN** the selected fiber reaches the runtime-owned internal-instruction budget without reaching another quantum-ending operation
- **THEN** its committed position is preserved, its quantum ends, and it is placed after already-runnable sibling fibers without exposing an authored `Yield`

### Requirement: Compiled plans contain explicit structural continuations
The compiler SHALL emit stable structural continuation instructions for authored control flow. Conditional paths SHALL converge at `IfJoin`, loops SHALL use explicit loop-back and loop-exit targets, and accepted root fan-out scopes SHALL use `ScopeJoin` and `ScopeExit` positions distinct from semantic branch/item `Return` and workflow `End`.

#### Scenario: Fan-out scope is compiled
- **WHEN** an authored root `Parallel` or bounded root `ForEach` with `WhenAll` or `WhenAllOutcomes` is compiled
- **THEN** the plan contains explicit scope join and scope exit positions used for terminal-result collection, cleanup, merge, and parent continuation

### Requirement: Structured scopes preserve the parent fiber
Every accepted root fan-out construct SHALL compile to a single-entry/single-exit execution scope.

#### Scenario: Contract checks across all cases
- **WHEN** validating structured execution against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Starting a scope SHALL suspend and preserve the parent fiber, release its execution-path token, and resume the same parent fiber only after the scope reaches its join outcome and the parent reacquires a token. Starting fixed root `Parallel` SHALL create every authored branch fiber with deterministic identity before scheduling any branch; there SHALL be no separate branch or live-fiber admission resource. Starting root `ForEach` SHALL commit its finite item metadata and create item fibers only through its separate bounded admitted-item rule.

#### Scenario: Hand-built nested fan-out reaches compilation
- **WHEN** a stale or manually constructed graph places `Parallel`, `ForEach`, or `While` inside a nested, branch, item, or leased body
- **THEN** compiler defense rejects the graph before registration instead of creating another fan-out scope

#### Scenario: Fixed Parallel starts above the path ceiling
- **WHEN** a fixed root `Parallel` contains more branches than `MaxConcurrentExecutionPathsPerInstance`
- **THEN** every branch fiber exists at scope start and runnable branches wait only for path tokens in authored order

### Requirement: Local fibers use bounded execution-path scheduling
The runtime SHALL schedule runnable local workflow fibers under the positive host-owned `MaxConcurrentExecutionPathsPerInstance` ceiling.

#### Scenario: Contract checks across all cases
- **WHEN** validating structured execution against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

A runnable root, branch, or item fiber SHALL own one logical execution-path token; parking on a wait, delay, resource request, or join SHALL release it, and progression SHALL reacquire it. The scheduler SHALL use stable authored branch order or item index with persisted next-selection and, for `ForEach`, next-admission positions so every continuously runnable admitted fiber receives a turn within a bounded number of sibling quanta. Each quantum SHALL execute at most one user step and at most the positive configured `MaxInternalInstructionsPerQuantum`, whose default is 1024. No implementation-only live-fiber ceiling SHALL reject, delay, or terminally fail an otherwise accepted workflow.

#### Scenario: Parent fans out under a ceiling of one
- **WHEN** the parent reaches root `Parallel` or root `ForEach` while the host path ceiling is one
- **THEN** the parent releases its token before child scheduling and reacquires only for merge or continuation, so path-token capacity alone cannot create a parent-held-token deadlock

### Requirement: Bounded root ForEach uses dynamic isolated item fibers
Root-only `ForEach` in both modes SHALL compile to a dynamic execution scope from one finite fixed-codec-detached item snapshot.

#### Scenario: Contract checks across all cases
- **WHEN** validating structured execution against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

`ForEachOptions.MaxItems` SHALL be positive, optional `MaxConcurrency` SHALL be positive when present, and the selected snapshot SHALL be rejected before partial admission when it exceeds the authored item or applicable encoded-value bound. Stable zero-based item indexes SHALL determine fiber identity, admission order, result order, and replay identity. Each item SHALL execute with isolated private state projected only from its detached item and index. At most the lower of the host path ceiling and optional node-local limit SHALL be admitted as nonterminal item scopes. Parking SHALL release the item's path token but retain its admitted-item slot until terminal. Eventual admission of every item SHALL be conditional on admitted items not depending on pending items.

#### Scenario: Durable host restarts after snapshot commit
- **WHEN** a durable host reloads a scope with terminal and unfinished item records
- **THEN** it reuses the committed snapshot and identities, does not run the selector again, and re-admits unfinished items in index order without persisting host-local tokens

#### Scenario: ForEach snapshot is empty
- **WHEN** the detached selected list contains no items
- **THEN** no item is admitted and the selected merge executes once with an empty ordered collection

#### Scenario: Admitted items await a pending item
- **WHEN** every admitted item parks awaiting an effect that only a later pending item can produce
- **THEN** the pending item remains unadmitted while the admitted-item limit is full, and v1 does not claim global progress for that authored dependency

### Requirement: Merge is explicit, deterministic, and side-effect free
Every `WhenAll` or `WhenAllOutcomes` scope SHALL declare exactly one merge operation.

#### Scenario: Contract checks across all cases
- **WHEN** validating structured execution against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

`WhenAll` merge SHALL receive successful branch or item results in stable authored/index order and run only when all children succeed. `WhenAllOutcomes` merge SHALL receive one immutable success-or-failure outcome for every child in the same stable order after all children become terminal. Either merge SHALL execute without asynchronous work or external side effects and SHALL replace the preserved parent state as one logical committed transition.

#### Scenario: Host crashes around merge
- **WHEN** a host crashes before or after the merge commit
- **THEN** replay either executes the uncommitted merge from persisted ordered inputs or observes the committed merged state without rerunning completed child bodies

### Requirement: Join policies define one scope outcome
`WhenAll` SHALL wait for every branch or item to become terminal, SHALL merge once only when all succeed, and otherwise SHALL fail after all finish without automatically cancelling siblings.

#### Scenario: Contract checks across all cases
- **WHEN** validating structured execution against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

One failure SHALL be preserved directly; multiple failures SHALL become `SFE-JOIN-FAILED` with causes ordered by authored branch or item index. `WhenAllOutcomes` SHALL wait for every child, merge the complete ordered success/failure outcomes once, and complete the scope successfully. An ancestor cancellation, termination, or workflow deadline SHALL suppress either merge instead of creating a merge-visible cancellation outcome.

An ephemeral business failure's original exception SHALL be associated with its
actual failure/attempt identity before terminal publication, not guessed later
from code, message, path or occurrence values that can repeat. Retry selection,
late timeout completions and terminal-winner election SHALL not replace an already
committed failure or attach an unrelated exception. A single propagated step
failure SHALL preserve that association. A true aggregate SHALL expose only
ordered detached causes and no invented live AggregateException. WhenAllOutcomes
SHALL continue to supply detached data, and a successful recovery SHALL not retain
obsolete original exception references as a terminal failure. Ephemeral fiber records MAY carry detached type text but SHALL never carry live
Exception objects. Durable engine-produced fiber, checkpoint, outbox, projection
and provider failure records SHALL NOT capture ExceptionType; their persisted
failure bytes SHALL remain byte-identical to base 0a8e375. This does not prohibit
supported typed application payloads from using the shared failure-value codec;
it does not add live exceptions or type capture to durable failure production.
Existing sibling completion, join ordering and no-automatic-sibling-cancellation
semantics SHALL remain unchanged.

#### Scenario: A WhenAll branch fails
- **WHEN** any `WhenAll` branch commits failure before the scope joins
- **THEN** remaining branch work is allowed to reach terminal, merge does not execute, and the scope fails with the ordered failure result

#### Scenario: A WhenAllOutcomes branch fails
- **WHEN** fixed branches reach a mixture of success and failure in any completion order
- **THEN** the merge executes once with authored-order success/failure outcomes and the parent resumes from its replacement state

#### Scenario: Ancestor terminal transition wins
- **WHEN** workflow cancellation, termination, or workflow deadline commits while the scope is active
- **THEN** child work is signalled or fenced, merge is suppressed, and no branch or item cancellation outcome is fabricated

#### Scenario: Identical failures occur at a repeated authored site
- **WHEN** distinct attempts or loop occurrences produce exceptions with equal type/message/path values
- **THEN** the terminal winner's actual object is selected by failure identity and no previous object is substituted

#### Scenario: A failed branch is recovered as data
- **WHEN** WhenAllOutcomes consumes a failed branch/item and the workflow later completes successfully
- **THEN** no output-unavailable wrapper is manufactured and obsolete live exception associations are released without changing detached cause values

### Requirement: Scope ownership covers every residual obligation
Every wait, timer, pending resume, child scope, resource ticket, retry record, and cancellation record created by a fiber SHALL persist its owning `FiberId` and `ScopeId`. A scope SHALL NOT complete or disappear until every non-detached owned obligation is completed, durably released, or transferred to its separately governed terminal ownership state.

#### Scenario: Scope reaches its join
- **WHEN** every child is terminal and the selected join can be evaluated
- **THEN** cleanup and ownership transitions commit before or atomically with the join result and parent continuation
