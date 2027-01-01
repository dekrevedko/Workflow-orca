## Purpose

Define the operator-facing query and command surface used to inspect and control OrcaCore workflow instances.

## Requirements

### Requirement: Management API is scope-oriented and fluent
The ordinary management interface SHALL use the exact typed definition and instance handles approved by the matrix.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The common `IWorkflowDefinitionRegistry` SHALL expose all resultless/resultful ephemeral/durable registration overloads and return the matching typed handle through its closed `Registered` result or resolve an already registered exact typed reference through `GetRequiredHandle`; engine-mode mismatch or missing statically inspectable host capabilities SHALL return `HostIncompatible` before mutation. Exact-reference lookup SHALL never register and SHALL throw `WorkflowDefinitionNotRegisteredException` when absent or stale. Each definition handle SHALL remain the sole owner of typed `StartOrGetAsync` and `GetInstanceAsync`; each instance handle SHALL expose only detached snapshot/state queries, cancellation request, and termination, with typed output query added only by `WorkflowInstanceHandle<TOutput>`. State inspection SHALL remain separate from committed workflow output inspection.

The instance-handle allowlist SHALL additionally include the passive
WaitForSettlementAsync(CancellationToken) observation on already-issued ephemeral
handles. It SHALL grant no instance lookup, mutation, replay, payload retention or
provider authority. It SHALL not add a definition/global settlement method or
start-result settlement helper. Durable inherited calls SHALL reject as unsupported
without a provider request.

#### Scenario: Operator targets one workflow instance
- **WHEN** an operator selects a known instance in either execution mode
- **THEN** `GetSnapshotAsync`, `GetStateAsync<TState>`, optional typed `GetOutputAsync`, `RequestCancellationAsync`, and `TerminateAsync` provide the exact typed results and errors

#### Scenario: Application resolves a configured workflow
- **WHEN** runtime code supplies an exact typed reference installed by the host's staged definition batch
- **THEN** `GetRequiredHandle` returns the typed definition handle without registration, a cast, keyed DI, or another workflow client abstraction

#### Scenario: Operator looks for bulk querying
- **WHEN** an operator inspects ordinary v1 handles
- **THEN** engine-wide/definition selections, `Where`, list/count/statistics, and bulk mutation members are absent

#### Scenario: Settlement authority belongs to an issued handle
- **WHEN** a caller retains an accepted ephemeral handle after its start key later expires
- **THEN** settlement observation addresses only that original receipt; no new start, key lookup or replacement-instance access occurs

### Requirement: Filtering semantics are constrained and translatable
Management filtering SHALL use a constrained, translatable predicate model over queryable runtime metadata rather than arbitrary runtime delegates.

#### Scenario: Durable provider evaluates a filter
- **WHEN** an operator filters instances by status, definition, or timestamps
- **THEN** the filter can be translated consistently across in-memory and durable execution modes

### Requirement: Inspection exposes operationally useful metadata
The management surface SHALL expose active waits, runtime status, timestamps, grouped statistics, and related operational metadata without requiring business payload deserialization alone.

#### Scenario: Operator investigates waiting instances
- **WHEN** an operator queries for waiting workflows
- **THEN** the resulting inspection surface includes wait identity, correlation data, and runtime metadata needed for troubleshooting

### Requirement: Command availability follows execution-mode capability
Shared instance handles SHALL expose only cooperative idempotent cancellation request and immediately fenced termination.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

`Completed`, `Failed`, `TimedOut`, `Cancelled`, and `Terminated` SHALL remain immutable terminal statuses. Public pause/resume, failed-instance/step retry, archive, purge, broad termination, retention/history, and engine-specific lifecycle commands SHALL be deferred and absent. Application commands SHALL obtain time and protocol identifiers from the owning runtime. Advanced resource administration SHALL remain a separate host-management seam rather than a durable workflow instance method.

#### Scenario: Operator invokes a durable-only command in ephemeral mode
- **WHEN** a caller uses an ephemeral instance handle
- **THEN** durable-only methods are absent rather than callable and predictably rejected

#### Scenario: Durable command is invoked
- **WHEN** an operator requests cancellation or termination of a durable instance
- **THEN** runtime-owned identity/time and the single serialized mutation lane apply, and protected work still follows definite-cleanup/quarantine rules

#### Scenario: Deferred lifecycle command is requested
- **WHEN** a caller looks for pause, resume, retry, archive, purge, history, or broad selection mutation
- **THEN** the public member is absent until a separate lifecycle/authorization/retention amendment is approved

### Requirement: Typed committed root state and output are queryable
Both engines SHALL provide fixed-codec-detached root business-state inspection.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Resultful definitions SHALL additionally expose `WorkflowOutputResult<TOutput>` as pending, available, or unavailable; resultless definitions SHALL have no synthetic output. `GetStateAsync<TState>` SHALL return the last committed root state and fail with `WorkflowStateTypeMismatchException` for another type. `WorkflowInstanceHandle<TOutput>` SHALL expose `ValueTask<TOutput> WaitForOutputAsync(CancellationToken cancellationToken = default)`, and the start-result helper SHALL expose the callable shape `ValueTask<TOutput> WaitForOutputAsync<TOutput>(this WorkflowStartResult<WorkflowInstanceHandle<TOutput>> start, CancellationToken cancellationToken = default)` after projecting the handle through `GetHandleOrThrow()`. Neither mode SHALL return live state, in-flight attempt copies, branch/item-private payloads, or checkpoint/provider DTOs as snapshot/state/output values. The explicitly permitted ephemeral wrapper InnerException is a separate application-exception reference, not a value-inspection API.

Workflow output waiting SHALL subscribe before its first authoritative read and complete only from committed state. Ephemeral output waiting SHALL rely on notifications without periodic reads. After each authoritative read that returns Pending, a durable workflow output wait SHALL schedule another authoritative read no later than one second after that read completes, subject to provider and scheduler availability. A local commit hint MAY trigger an earlier read. A waiter SHALL serialize its reads and coalesce accumulated hints or elapsed intervals without catch-up bursts. Caller cancellation, host application stopping or disposal of the owning durable service provider SHALL signal cancellation to an outstanding read and SHALL stop scheduling new reads. Completion, cancellation and read failure SHALL release local subscriptions and timers when the outstanding read returns; a provider that does not honor cancellation can delay return. A missing projection SHALL surface as WorkflowInstanceNotFoundException. Other query/provider failures, including a missing checkpoint after a successful projection read, SHALL propagate to the caller, who may start a new wait. A terminal result without output SHALL throw typed `WorkflowOutputUnavailableException` carrying terminal status and optional `WorkflowFailure`. Caller cancellation SHALL cancel only the local wait and SHALL NOT request workflow cancellation or mutate runtime state.

Only an ephemeral output-unavailable wrapper for one elected business-step
failure MAY carry the original live exception graph in InnerException. That
application-provided graph can itself retain mutable application objects; it is
not a detached query result or a safe disposal/settlement proof. The engine SHALL
not inject live engine state, provider DTOs or DI services into that graph.
WorkflowFailure, including nullable ExceptionType text, SHALL remain detached and
authoritative. Snapshots, state/output values and typed branch/item failure data
SHALL never contain the live exception slot. Durable output-unavailable wrappers
SHALL not expose an original live exception.

#### Scenario: Durable business state is inspected
- **WHEN** a caller requests the registered root state type for a retained instance
- **THEN** management returns a detached value representing the last committed root business state

#### Scenario: Resultful workflow completed
- **WHEN** a caller queries a successful resultful instance through its typed handle
- **THEN** it receives the atomically committed `TOutput` and fixed outcome metadata separately

#### Scenario: Output commits while a caller starts waiting
- **WHEN** successful output commits before, during, or immediately after `WaitForOutputAsync` registers its notification
- **THEN** an authoritative read observes the committed output exactly once; a delivered local hint can complete the wait without advancing the fallback clock

#### Scenario: Output wait is cancelled by its caller
- **WHEN** the caller cancellation token wins while output is still pending
- **THEN** only that local wait is cancelled, while the workflow receives no cancellation request and remains eligible to complete

#### Scenario: Workflow terminates without output
- **WHEN** a resultful workflow reaches a terminal status that has no successful output
- **THEN** `WaitForOutputAsync` throws `WorkflowOutputUnavailableException` with that terminal status and optional committed failure

#### Scenario: Structured branches contain private state
- **WHEN** active branch or item fibers hold payloads of the same or another CLR type
- **THEN** root-state and output queries never select those private payloads

#### Scenario: A snapshot is taken beside an original-exception output wait
- **WHEN** a failed ephemeral instance is inspected and its eligible output wait throws
- **THEN** the snapshot/failure values remain detached and only that wrapper's InnerException holds the original application exception; inspecting it does not prove settlement

#### Scenario: Completion on another workflow host
- **WHEN** a durable output wait reads Pending and a second runtime commits successful output without notifying the waiting runtime
- **THEN** its next bounded recheck returns the detached committed result

#### Scenario: Remote terminal state has no successful output
- **WHEN** a different durable host terminalizes the workflow without output and no local hint is delivered
- **THEN** the next authoritative recheck throws the usual output-unavailable exception with the committed terminal status and optional failure

#### Scenario: A pending durable wait ends
- **WHEN** the caller cancels, its host stops, its service provider is disposed, or its query fails
- **THEN** that wait releases its observation resources, schedules no further reads and sends no workflow command

### Requirement: Management construction preserves one mutation lane
Management mutation handles SHALL be created by the owning runtime and SHALL NOT create fallback command processors, clocks, observers, or independent instance lanes.

#### Scenario: Management command races runtime work
- **WHEN** management mutation and workflow advancement target one durable instance concurrently
- **THEN** both use the configured serialization and conflict-handling path

### Requirement: Application wait snapshots expose authored facts
`WorkflowInstanceSnapshot.ActiveWaits` SHALL expose opaque `WaitId`, immutable `AuthoredLocation`, registration time and optional deadline. Exclusive waits SHALL expose exact contract and correlation. Each shared wait SHALL expose one ID, subscription name, all approved concrete contracts and optional resolved correlation filter without inventing a single contract. `ActiveWaits` SHALL omit passive declarations, `FiberId`, `ScopeId`, wait sequence, raw park reason and obligation ownership.

#### Scenario: Application lists active waits
- **WHEN** an operator inspects waits for a workflow with nested branches/items
- **THEN** results identify authored paths and matching data without runtime routing identities or a `WaitLong` kind

#### Scenario: A family wait races a delivery
- **WHEN** a reader spans a match of an unfiltered shared wait
- **THEN** one coherent revision shows the entire wait and member list or the resulting progression without that wait

### Requirement: Application projection models have one exact declaration
The application tier SHALL define exactly one `WorkflowInstanceSnapshot`, `ActiveWaitSnapshot`, cancellation status, termination status, registration/start result, and typed output-result family matching the normative matrix. Constructors that grant runtime authority SHALL remain internal, and public immutable data construction SHALL grant no management capability.

#### Scenario: Public management surface is inspected
- **WHEN** public baselines and declaration scans run
- **THEN** each approved model appears exactly once and no engine-local query/statistics/destructive-confirmation duplicate remains

### Requirement: Deferred management operations have no placeholder
Public pause/resume, failed-instance or failed-step retry, archive, purge, broad termination, eviction, retained history, selection, list/count/statistics, and lifecycle remediation SHALL be absent from v1 ordinary application handles and SHALL remain documented with re-entry requirements.

#### Scenario: Deferred operation is inspected
- **WHEN** compile, reflection, and package guards inspect application management
- **THEN** no callable member, obsolete alias, empty implementation, or confirmation DTO for a deferred operation exists

### Requirement: Single-instance terminal operations are exact
`RequestCancellationAsync` SHALL be cooperative and idempotent with `Requested`, `AlreadyRequested`, and `AlreadyTerminal`. `TerminateAsync` SHALL fence progression immediately with `Terminated` or `AlreadyTerminal` and SHALL apply definite cleanup or resource quarantine. Neither operation SHALL reopen an immutable terminal state or treat termination as proof external work stopped.

#### Scenario: Single instance is terminated
- **WHEN** a caller invokes terminate on an explicit instance handle
- **THEN** progression is fenced through the owning runtime lane with no redundant confirmation, broad-operation overload, or unsafe lease release

### Requirement: Named outcomes preserve their application type
Completion snapshots and typed output handles SHALL carry optional fixed `WorkflowOutcomeName`. Unnamed successful completion SHALL be absent rather than an empty/default value, and equality SHALL be exact ordinal.

#### Scenario: Operator filters by named outcome
- **WHEN** a caller compares a completed snapshot outcome
- **THEN** the fixed authored value uses exact matching with no case folding, trimming, or dynamic runtime selector

### Requirement: Workflow, wait, and step timeout facts remain distinct
The exact v1 application snapshot SHALL remain unchanged.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

It SHALL expose authored active-wait deadlines and SHALL represent terminal workflow timeout through `WorkflowInstanceStatus.TimedOut` plus detached `WorkflowFailure`. Running absolute workflow deadline and active attempt ordinal/deadline/outcome SHALL remain runtime/BCL telemetry or internal durable facts, not v1 application snapshot/history fields. Advanced lease diagnostics SHALL expose quarantine separately. No projection SHALL report any elapsed timeout as proof that protected external work stopped.

#### Scenario: Workflow exceeds its deadline during protected work
- **WHEN** the instance terminalizes by `CompleteWithin` while an external obligation remains ambiguous
- **THEN** the application snapshot shows `TimedOut` plus failure while advanced lease diagnostics separately show the capacity-reserving quarantine obligation, without adding running deadline/attempt fields to the application snapshot

### Requirement: Durable lease administration exposes reconciliation and trust state
Advanced host management SHALL expose the following exact pool and lease-discovery contract; these types SHALL remain outside ordinary workflow handles.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Status/snapshot/result values belong to `OrcaCore.Runtime.Protocol.ResourceGovernance` in `OrcaCore.Runtime.Protocol`; `IDurableResourcePoolManagement`, `IDurableResourceLeaseRecovery`, and `IDurableResourceLeaseDiagnostics` belong to `OrcaCore.Hosting.ResourceLeases` in `OrcaCore.Durable.Hosting`. The runtime SHALL mint and commit `LeaseProtectionToken` with the queued obligation before capacity admission, while author code receives it only after grant through `StepContext<TState>.ResourceLease`.

```csharp
public enum DurableResourceLeaseObligationStatus
{
    Queued,
    PendingCommit,
    Held,
    ReviewMarked,
    AmbiguousHeld,
    Quarantined,
    Released,
    LeaseLost
}

public sealed record DurableResourceLeaseTicketSnapshot(
    string TicketId,
    ResourcePoolName Pool,
    int Units,
    long ProviderGeneration,
    DateTimeOffset ReviewDeadline,
    bool ReviewMarked);

public sealed class DurableResourceLeaseObligationSnapshot
{
    internal DurableResourceLeaseObligationSnapshot();
    public string ObligationId { get; }
    public InstanceId InstanceId { get; }
    public DefinitionId DefinitionId { get; }
    public DefinitionVersion DefinitionVersion { get; }
    public int Generation { get; }
    public string FiberOccurrence { get; }
    public string ScopeOccurrence { get; }
    public AuthoredLocation AuthoredLocation { get; }
    public LeaseProtectionToken ProtectionToken { get; }
    public DurableResourceLeaseObligationStatus Status { get; }
    public IReadOnlyList<DurableResourceLeaseTicketSnapshot> Tickets { get; }
    public DateTimeOffset? QuarantinedAt { get; }
    public StopConfirmationId? AcceptedConfirmationId { get; }
}

public abstract record DurableResourcePoolResizeResult
{
    private protected DurableResourcePoolResizeResult();

    public sealed record Applied(
        ResourcePoolOperationId OperationId,
        ResourcePoolName Pool,
        int Capacity,
        DurableResourcePoolSnapshot Snapshot)
        : DurableResourcePoolResizeResult;

    public sealed record Conflict(
        ResourcePoolOperationId OperationId,
        ResourcePoolName RecordedPool,
        int RecordedCapacity,
        ResourcePoolName AttemptedPool,
        int AttemptedCapacity)
        : DurableResourcePoolResizeResult;
}

public interface IDurableResourcePoolManagement
{
    ValueTask<IReadOnlyList<DurableResourcePoolSnapshot>> ListAsync(
        CancellationToken cancellationToken = default);

    ValueTask<DurableResourcePoolSnapshot> GetAsync(
        ResourcePoolName pool,
        CancellationToken cancellationToken = default);

    ValueTask<DurableResourcePoolResizeResult> ResizeAsync(
        ResourcePoolName pool,
        int capacity,
        ResourcePoolOperationId operationId,
        CancellationToken cancellationToken = default);
}

public interface IDurableResourceLeaseDiagnostics
{
    IAsyncEnumerable<DurableResourceLeaseObligationSnapshot> EnumerateOutstandingAsync(
        CancellationToken cancellationToken = default);

    ValueTask<DurableResourceLeaseObligationSnapshot?> GetAsync(
        LeaseProtectionToken protectionToken,
        CancellationToken cancellationToken = default);
}
```

`ListAsync` and `GetAsync` SHALL return `DurableResourcePoolSnapshot` values whose `ConfiguredCapacity` is the current capacity in the latest committed full state, including all accepted resizes, plus total reserved units, resize debt, queued request count, and oldest review deadline. `DurableResourcePoolDefinition.Capacity` remains immutable creation capacity used for later-host startup agreement and SHALL NOT be compared to or reset from current capacity. `GetAsync` and `ResizeAsync` SHALL throw `ResourcePoolNotConfiguredException` with code `WF-RESOURCE-POOL-NOT-CONFIGURED` for an unknown pool before mutation. `ResizeAsync` SHALL throw `ArgumentOutOfRangeException` for capacity less than one before operation-ID binding or mutation. First valid application of a resize operation SHALL persist and return `DurableResourcePoolResizeResult.Applied`; for a binding containing a stored response, exact replay of the same operation ID, pool, and capacity SHALL return the originally recorded `Applied`; reuse of that operation ID with another pool or capacity SHALL return `Conflict` containing both recorded and attempted facts and SHALL perform no mutation.

A resize binding written by an older producer can lack its stored response. Exact replay of such a binding SHALL return the original `Applied` when the selected latest full state is the poststate of that operation and proves its originally returned values. Otherwise exact replay SHALL throw `InvalidOperationException` indicating that the original response is unavailable, without writing state. An unavailable legacy response SHALL NOT by itself prevent current reads, a resize with a fresh operation ID, or a known changed-intent `Conflict`.

`EnumerateOutstandingAsync` SHALL discover every queued, capacity-reserving, reconciliation-required, or `LeaseLost` obligation, including crash-before-external-label/create cases; it SHALL exclude ordinary released/cancelled history. `GetAsync` SHALL correlate by exact `LeaseProtectionToken` and MAY return a retained confirmed-release tombstone as `Released` with the accepted confirmation ID. Owner occurrence, ticket, and obligation facts SHALL be runtime-created and immutable; ticket collections SHALL reject null entries and be defensively copied. `LeaseProtectionToken` is the public correlation identity, while obligation ID, fiber/scope occurrence, ticket ID, and provider generation preserve the fuller exact identity required by certification. This public advanced interface has no caller-identity or per-call authorization parameter and is a trusted in-process host-management diagnostic seam, not ordinary workflow bulk management. V1 exposes no remote diagnostics endpoint; any host adapter that adds one SHALL separately authorize access, redact protection/ownership facts, and return no partial snapshot on denial.

Trusted stop proof SHALL use the separate `IDurableResourceLeaseRecovery` confirmation interface and its exhaustive typed statuses. Evaluation SHALL use total precedence: an ID bound to another token is `ConfirmationConflict`; the same ID already accepted for this token or a token released by accepted confirmation is `AlreadyConfirmed`; a live `PendingCommit`, `Held`, `ReviewMarked`, or `AmbiguousHeld` owner is `NotConfirmable`; a quarantined token with an unused ID is `Released`; and a normally released, unknown, or purged token is `TokenNotFound`. No ordinary workflow handle, author renewal, force-release API, or deletion/time/terminality shortcut SHALL exist.

#### Scenario: Operator inspects a marked ambiguous obligation
- **WHEN** owner reconciliation cannot prove release safe after a review timestamp
- **THEN** the pool snapshot still includes its reserved units and review deadline while `IDurableResourceLeaseDiagnostics` returns an immutable token-correlated owner/ticket projection outside the ordinary application facade

#### Scenario: Operator discovers an orphan without an external label
- **WHEN** a crash leaves a pending, ambiguous, quarantined, or `LeaseLost` obligation before an integration persisted its external label
- **THEN** `EnumerateOutstandingAsync` still exposes its exact protection token, workflow owner, status, pool/unit tickets, review state, and confirmation state for trusted reconciliation

#### Scenario: Operator requests release without stop proof
- **WHEN** owner resume is fenced but protected work is not causally stopped or end-to-end fenced
- **THEN** the obligation remains capacity-reserving quarantine and no waiter is granted

#### Scenario: Trusted integration confirms stop
- **WHEN** a trusted reconciler calls `IDurableResourceLeaseRecovery.ConfirmProtectedWorkStoppedAsync` with the exact `LeaseProtectionToken` and a fresh idempotent `StopConfirmationId` after proving protected work terminal, absent, or fenced
- **THEN** compare-and-act returns `Released`, `AlreadyConfirmed`, `NotConfirmable`, `TokenNotFound`, or `ConfirmationConflict` according to the exhaustive confirmation matrix and releases at most once

#### Scenario: Confirmation ID is already bound elsewhere
- **WHEN** a confirmation ID bound to another token is presented for a live, confirmed, normally released, unknown, or quarantined target token
- **THEN** `ConfirmationConflict` wins before target-token state evaluation and no capacity changes

#### Scenario: Downward resize creates debt
- **WHEN** configured capacity falls below reserved units
- **THEN** management reports `max(0, reserved - configured)`, revokes nothing, and reports no new grant until debt is zero and the next request fits

#### Scenario: Resize operation is replayed or conflicts
- **WHEN** one `ResourcePoolOperationId` is repeated with the same pool/capacity or reused with different intent
- **THEN** exact replay of a binding containing a stored response returns the originally persisted `Applied`, while changed intent returns `Conflict` with recorded/attempted facts and performs no mutation

#### Scenario: Legacy resize has no stored original response
- **WHEN** exact replay names a resize binding written by an older producer without its stored response
- **THEN** the original Applied is returned when the selected latest full state is the poststate of that operation and proves its originally returned values; otherwise InvalidOperationException reports that the original response is unavailable and performs no mutation
- **AND** absence of a legacy response alone does not prevent current reads, fresh resize operation IDs or known changed-intent Conflict

#### Scenario: Pool is missing or resize capacity is nonpositive
- **WHEN** management names an unconfigured pool or requests zero/negative capacity
- **THEN** the typed unknown-pool or range exception occurs before operation-ID binding, aggregate mutation, queue change, or provider append

### Requirement: DAG terminal waiting is notification-driven
`DagRunHandle` SHALL expose `ValueTask<DagRunSnapshot> WaitForTerminalAsync(CancellationToken cancellationToken = default)`.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The wait SHALL register a terminal notification before rechecking authoritative DAG state, complete immediately or after notification with one terminal snapshot or the typed integrity-fault or observer-capacity outcome defined below, and SHALL NOT poll. An initial authoritative read MAY resolve a terminal or integrity-fault result before a subscription is needed. When pending, attach to a live shared local observation at the observed version or subscribe and recheck. The periodic recheck for durable workflow output SHALL NOT be installed on a DAG terminal observer. Caller cancellation SHALL cancel only the local wait and SHALL NOT request DAG-run or child cancellation.

The internal integrity-fault run state is nonterminal and SHALL be neither a public status value nor a terminal result. `DagRunFaultedException`, with stable code `DAG-RUN-FAULTED` and carrying the run id, SHALL mean that an authoritative recheck observed a committed checkpoint in that state; it SHALL NOT mean that a fault was committed at some point during the wait. `WaitForTerminalAsync` SHALL throw it when its first authoritative recheck, or any recheck that follows a committed-change notification, observes the faulted state. The integrity-fault commit SHALL wake registered waiters through the same committed notification boundary as every other run change, and a waiter SHALL always recheck the latest committed checkpoint rather than the version named by the notification. A fault that was committed and authoritatively reconciled before the waiter rechecked SHALL NOT be reported: the waiter SHALL observe the reconciled nonterminal checkpoint and continue waiting, and SHALL NOT inspect committed transitions between its last observed version and the latest checkpoint. The wait SHALL NOT return a snapshot for a run it observed as faulted and SHALL NOT wait or poll for reconciliation; a wait started after authoritative reconciliation SHALL behave as an ordinary wait. `GetSnapshotAsync` SHALL keep returning a detached nonterminal snapshot of a faulted run with a null completion time and the run status that was committed before the fault, derived from the committed checkpoint alone so that it is identical before and after host restart: `CancellationRequested` when any node is `CancellationRequested` or `Cancelled`, otherwise `Running`. That derivation SHALL be exact because only a committed run-cancellation request produces either node state and every nonterminal run carrying such a request retains at least one such node. `RequestCancellationAsync` on a faulted run SHALL return `AlreadyRequested` when the derived status is `CancellationRequested`, and SHALL otherwise throw `DagRunFaultedException` without committing a cancellation request or any other record.

A host SHALL share one live physical subscription among concurrent waits for the same run and
observed version. Each caller SHALL retain its own cancellation and receive a detached public
snapshot. A cancelling caller SHALL leave peer waits and the run untouched. The final departure
SHALL stop and clean up the shared registration. Cleanup SHALL remain scoped to that registration
and preserve any successor observation.

When initial registration or renewal reports capacity exhaustion at the head, the host SHALL
authoritatively recheck the run once for the shared observation. A terminal or observed integrity-fault
result SHALL take precedence. Otherwise the host SHALL throw `DagObserverCapacityException`
to each pending public peer with code `DAG-OBSERVER-CAPACITY`, the run ID and the capacity bound.
The outcome is retryable. The public wait SHALL NOT poll for capacity. Internal child peers SHALL
use the shared child-only recheck path. Cleanup of the lost lease SHALL retain exact identity
and SHALL NOT unregister an observation that filled its slot.

#### Scenario: DAG terminal commit races waiter registration
- **WHEN** the DAG run terminalizes before, during, or immediately after `WaitForTerminalAsync` registers its notification
- **THEN** subscribe-then-recheck returns the committed terminal snapshot without a missed wakeup or polling

#### Scenario: DAG terminal wait is locally cancelled
- **WHEN** the caller cancellation token wins while the DAG remains nonterminal
- **THEN** only that waiting call is cancelled, while DAG admission, running children, and run cancellation state remain unchanged

#### Scenario: DAG run was faulted before the wait began
- **WHEN** `WaitForTerminalAsync` is called for a run whose integrity fault is already committed
- **THEN** it throws `DagRunFaultedException` after the first authoritative recheck, and `GetSnapshotAsync` still returns the nonterminal snapshot with the pre-fault run status

#### Scenario: Integrity fault commits after waiter registration
- **WHEN** an integrity fault commits while a registered waiter is pending and is still the committed state when that waiter rechecks
- **THEN** the committed notification wakes that waiter and it throws `DagRunFaultedException` without a missed wakeup or polling

#### Scenario: Fault and reconciliation both commit before the waiter rechecks
- **WHEN** a registered waiter is held until an integrity fault and its authoritative reconciliation have both committed
- **THEN** its recheck observes the reconciled nonterminal checkpoint, no `DagRunFaultedException` is thrown for the earlier fault, and the wait continues to the eventual terminal snapshot

#### Scenario: Run is faulted before any cancellation request
- **WHEN** a run with no committed cancellation request is faulted and the host restarts
- **THEN** its snapshot reports `Running`, and `RequestCancellationAsync` throws `DagRunFaultedException` and commits nothing

#### Scenario: Run is faulted after a cancellation request
- **WHEN** a run with a committed cancellation request is faulted and the host restarts
- **THEN** its snapshot reports `CancellationRequested`, and `RequestCancellationAsync` returns `AlreadyRequested`

#### Scenario: Faulted run is reconciled
- **WHEN** authoritative reconciliation restores a faulted run and a caller waits again
- **THEN** the new wait behaves as an ordinary notification-driven wait and returns the eventual terminal snapshot

#### Scenario: A saturated pending run still accepts a local peer
- **WHEN** a host has an active observation at the run's current version and a second caller requests waiting on that host
- **THEN** both waits share the existing physical slot and can cancel independently

#### Scenario: A new public wait finds no slot
- **WHEN** a provider denies a new subscription at the current head and the authoritative recheck remains pending
- **THEN** the caller receives the typed capacity exception and no existing observer or DAG state changes

#### Scenario: Internal child observation reaches the bound
- **WHEN** its addressed subscription cannot enter at capacity and the child completes on another host
- **THEN** bounded shared authoritative run rechecks preserve progress for the internal child observation without adding polling to the public DAG wait

#### Scenario: A shared observer loses its lease at capacity
- **WHEN** a lease expires during a host pause, another recipient takes its slot, and a renewal from an observation shared by public and internal child peers is denied
- **THEN** one authoritative recheck determines the current run state, pending public peers receive typed exhaustion, child peers retain bounded child-only rechecks, and the replacement keeps its slot and notice

### Requirement: Ephemeral terminal retention requires physical settlement
Automatic ephemeral terminal retention SHALL protect every accepted active, waiting, delayed, or cancellation-requested instance and every terminal instance with runtime-owned physical attempts, callbacks, pending commits, continuations, or cleanup still unsettled.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

The runtime SHALL register per-instance root/branch/item physical ownership before dispatch and remove it on definitive completion, independently of whether throttles or transient pools are configured. Terminal status alone, elapsed time, or a free logical path token SHALL NOT be settlement proof. Retirement SHALL NOT cancel work, release a physical governance slot early, change immutable terminal status, or claim application-spawned external effects stopped.

An unaccepted provisional start SHALL remain runtime-owned until either atomic facade acceptance or definitive abort. Caller cancellation of `StartOrGetAsync` observed after runtime creation and before acceptance, or an exception after `Init` before acceptance, SHALL abort that provisional unit. Before surfacing that cancellation/exception, abort handling SHALL fence the unit through its owning mutation lane to `Terminated`, or preserve an already committed immutable terminal status, using cleanup authority independent of the cancelled caller token. The unit SHALL have no published facade binding, start-key binding, or reachable application handle, SHALL remain outside the accepted terminal-retention budget, and SHALL be released eagerly once every owned physical attempt/callback/commit has settled, even with `TerminalRetention` omitted. If acceptance wins the acceptance/abort race, the start SHALL return `Accepted`; subsequent cancellation of that start token SHALL NOT abort the accepted workflow. The caller-visible abort SHALL retain the original cancellation/exception. No cancellation/exception/not-found result SHALL imply that the workflow never ran or that retrying its unbound key is safe for external effects.

#### Scenario: Timeout fences an uncooperative attempt
- **WHEN** a runtime-owned task remains incomplete after the workflow becomes `TimedOut`, `Cancelled`, or `Terminated`
- **THEN** the runtime instance, facade binding, payload and start binding remain protected beyond age/count limits until physical settlement is established

#### Scenario: Active work is parked
- **WHEN** an instance is waiting on an event, delay, retry, governance admission, or a structured join
- **THEN** automatic terminal retention leaves its runtime state and key bound regardless of current memory pressure or elapsed age

#### Scenario: All owned work eventually settles
- **WHEN** terminal root/branch/item attempts and owned callbacks/commits finish
- **THEN** the published instance becomes eligible through the same lifetime protocol without a public eviction call or a claim about untracked external work

### Requirement: Ephemeral terminal retention retires one complete ownership unit
An enabled policy SHALL retire runtime instance/state/output/failure ownership, facade instance binding, exact start binding, and obsolete instance-owned routing/timer/notification/retention records together, including every entry for the instance in the internal event router's `accepted` event-deduplication map.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

It SHALL preserve definition registrations and SHALL NOT replace removed records with unbounded retired-ID or key tombstones. The host SHALL stamp monotonic settlement age once after both physical settlement and facade publication, plus a unique increasing settlement ordinal. At publication/settlement, final admitted-operation pin release, and each non-overlapping sweep, it SHALL first retire eligible units at or beyond maximum age, then retire eligible units by oldest settlement ordinal until their host-wide count is at most `MaxRetainedInstances`. The triggering lifetime operation SHALL enforce the count before completion. Reads and key replay SHALL NOT refresh age/order. Age retirement SHALL run during idle hosts on the first sweep at/after expiry, subject to scheduling delay. Active/unsettled and transiently pinned units SHALL be protected in addition to that eligible-terminal budget; after all work and admitted operations settle, owned per-instance payloads and metadata SHALL plateau at the configured retained count. The policy SHALL promise neither a minimum retention duration under count pressure nor a total byte/process-memory ceiling.

#### Scenario: Count pressure spans definitions
- **WHEN** more than the configured count of eligible terminal units exists across several registered definitions
- **THEN** the oldest settlement ordinals retire first and runtime/facade/start/payload records obey the same host-wide bound

#### Scenario: Idle age expiry follows settlement
- **WHEN** monotonic age reaches `MaxAge` with no new application calls
- **THEN** the next scheduled sweep retires the unit, while wall-clock changes and repeated reads/replays never extend its settlement age

#### Scenario: Workflow completes before start publication
- **WHEN** runtime execution completes synchronously before the facade has published its accepted instance/start binding
- **THEN** retention observes one coherent published unit and cannot leave a start binding or handle pointing at already removed runtime data

#### Scenario: A provisional start fails
- **WHEN** a start creates runtime-owned records but fails or is aborted before facade acceptance
- **THEN** the owning lane fences the unaccepted unit to `Terminated` unless it is already immutably terminal, no facade/start binding or handle is published, and the unit is released outside the retained budget immediately after physical settlement even when the policy is disabled

#### Scenario: Start cancellation occurs during the first step
- **WHEN** the start caller cancels its token after `Init` created the provisional runtime instance but before facade acceptance, while the first physical step is running
- **THEN** abort handling uses its own cleanup authority to terminally fence the unpublished unit, preserves the caller's cancellation result, protects the remaining physical work until it returns, and eagerly releases the unit after settlement instead of leaving an unreachable `Running` instance

#### Scenario: An exception escapes after Init
- **WHEN** an exception escapes a start after runtime creation but before acceptance
- **THEN** the original exception reaches the caller after the owning-lane terminal fence, existing terminal status is preserved if present, no key/handle is published, and all provisional runtime/router/timer payload records are released after physical settlement

#### Scenario: Accepted publication wins cancellation
- **WHEN** facade acceptance linearizes before the start-token cancellation can abort its provisional unit
- **THEN** the caller receives `Accepted`, its instance/key remain published, and the later start-token cancellation cannot substitute for the instance handle's explicit workflow-cancellation operation

### Requirement: Retired ephemeral handles have deterministic outcomes
Handles SHALL carry identity without extending retained payload lifetime.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Operation admission and retirement SHALL share a linearization boundary. A snapshot/state/output query admitted before retirement SHALL pin a coherent unit until it captures a detached result. A pre-existing `WaitForOutputAsync` SHALL subscribe and authoritatively recheck under that protocol, retain an operation pin until detached successful output or terminal failure is captured, and settle without polling or a missed wakeup even if count/age pressure races notification. Completion/error/local caller cancellation SHALL release that pin exactly once; caller cancellation SHALL NOT cancel the workflow. Obtaining a handle alone SHALL NOT grant a pin to later calls. After retirement, `GetInstanceAsync` and every ordinary runtime query/command on an existing handle SHALL throw existing `WorkflowInstanceNotFoundException`, code `WF-INSTANCE-NOT-FOUND`, carrying that handle's original ID; no replacement instance SHALL be targeted. Previously detached values and completed wait results SHALL remain caller-owned and valid. For a retained instance, existing definition/type mismatch behavior SHALL remain unchanged.

WaitForSettlementAsync on an already-issued ephemeral handle SHALL be the one
passive exception to the post-retirement operation rule. Retirement already
requires terminal physical settlement; the original handle's receipt SHALL return
successful completion without runtime lookup, payload resurrection, a new pin or a
global tombstone registry. Obtaining a replacement handle by an old retired ID
SHALL still fail. The settlement observer SHALL not delay count/age retirement.
An admitted output waiter SHALL atomically capture the elected original exception
alongside its detached failure before releasing its pin; a later retirement SHALL
clear the engine's reference but cannot revoke caller-owned exception objects.

#### Scenario: A stale handle is reused after its key starts a new instance
- **WHEN** a unit has retired and a later start reuses its former key
- **THEN** ordinary runtime queries/commands through the old handle fail with not-found for the old ID, its passive settlement receipt remains completed, and the new handle addresses only the new runtime-minted ID

#### Scenario: Output notification races retirement
- **WHEN** count/age pressure selects a newly terminal instance with already admitted output waiters
- **THEN** each waiter captures its detached output or typed terminal failure before pin release and no waiter hangs or becomes spuriously not-found

#### Scenario: Caller cancels one output wait
- **WHEN** local cancellation wins for one admitted waiter
- **THEN** only its subscription/pin is released and the workflow and other waiters remain unchanged

#### Scenario: Read and retirement interleave
- **WHEN** a query races the retirement visibility boundary
- **THEN** it either completes from a pinned detached value or returns typed not-found, with no partially removed state or live payload reference

#### Scenario: Count pressure retires a result between start return and observation
- **WHEN** `StartOrGetAsync` has returned `Accepted` for a completed unit and enough other units settle to retire it by count before the caller's direct or start-result-helper `WaitForOutputAsync` is admitted
- **THEN** the wait throws `WorkflowInstanceNotFoundException` for the original ID even though that job ran and may have produced output or side effects; replay of its now-unbound key creates a fresh ID with `WasExisting = false` and may repeat side effects, so not-found after acceptance SHALL NOT be interpreted as proof the run never started or as permission for an effect-safe retry

#### Scenario: Count retirement races a settlement waiter
- **WHEN** an accepted instance physically settles and count pressure retires it before or during the passive wait
- **THEN** the original receipt completes once and the waiter creates no retention pin; ordinary stale-handle runtime operations still report the original not-found ID

#### Scenario: A caller keeps a delivered exception past retirement
- **WHEN** retirement removes the instance and its live exception slot after an output waiter captured the original
- **THEN** engine references are released, while the caller's already delivered exception and detached failure remain caller-owned

### Requirement: Ephemeral start idempotency expires with atomic retirement
While an ephemeral unit is retained, protected, or pinned, its exact start key SHALL retain the current definition identity/version/fingerprint and fixed-codec input fingerprint binding.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Compatible replay SHALL return the same instance with `WasExisting = true`; incompatible replay SHALL return the existing typed conflict and perform no start. Actual retirement SHALL remove the unit and key in the same public visibility transition. Elapsed maximum age alone SHALL NOT unbind a key before retirement. After retirement, the unbound key SHALL accept another valid registered definition/input as a new start with a fresh runtime-minted ID and `WasExisting = false`. Concurrent replay, new start, completion and retirement SHALL serialize at that transition so no bound key points to absent runtime data and no current key admits two new instances. Host-local deduplication after retirement and physical external-effect exactly-once behavior SHALL NOT be promised.

#### Scenario: Duplicate arrives within the retained set
- **WHEN** a retained/protected unit's exact key and input are replayed
- **THEN** the original instance is returned and its retention age/order is unchanged; changed definition/input yields the existing closed conflict

#### Scenario: Former key is reused after retirement
- **WHEN** a valid start uses a key whose old unit was atomically retired
- **THEN** the runtime creates one fresh instance with `WasExisting = false` and old handles remain not-found

#### Scenario: Replay races retirement
- **WHEN** a duplicate start and retirement contend for the same unit
- **THEN** replay either observes the complete retained binding or starts after complete removal; it never reopens missing runtime data or forgets an unsettled binding

### Requirement: Ephemeral host shutdown closes admission atomically
One host-scoped Open-to-Closed boundary SHALL irreversibly close new business
admission without cancellation or producer sealing.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

ApplicationStopping, read from
its token state independently of callback ordering, SHALL establish only Closed.
Raw abortive disposal SHALL likewise only close, not initiate cancellation/join.
Only an admitted public StopAsync or the engine's own hosted StopAsync SHALL move
Closed to Stopping, closing first if still Open, and start the one cooperative-
cancellation/sealing/join operation. Close SHALL establish admission closure
independently of in-flight start reservations and execution lanes. It SHALL NOT
enumerate or cancel workflow work or run serialization or user code under the
visibility gate.

A start SHALL acquire host ownership before input fingerprinting and retain it
while holding or waiting for an in-flight start reservation, including pre-Init
time. In-flight start reservations SHALL be scoped to the exact
StartIdempotencyKey. Different keys SHALL proceed independently of each other's
reservations. A caller waiting for the same key SHALL recheck admission before
replaying, reporting a conflict, or reserving the key for another attempt.
Queued starts SHALL recheck admission before initialization and run no Init
if Closed won. A start whose initialization admission won before Closed
SHALL proceed normally through Init/attempts and MAY publish Accepted while Closed;
closing SHALL NOT abort it or convert successful pending-start completion to a
host-stopping error. The acceptance/abort election SHALL instead share the Stopping
visibility gate. Acceptance winning Stopping SHALL publish Accepted once; Stopping
then cancels remaining active workflow work separately. Only starts still unaccepted
when Stopping wins SHALL be unpublished and caller-independently fenced through
their owning lane, preserving immutable terminal status and authoritative original
error/caller cancellation, otherwise returning host-stopping. They SHALL release
physical capacity only after actual settlement in both retention modes. Closed
alone SHALL neither abort these initialized starts nor dispatch cancellation. An
initialization/attempt admission winning its applicable gate MAY begin/return later
outside the lock and SHALL remain owned.

After ordinary argument/token checks, new/replayed/conflicting StartOrGetAsync in
Closed or later SHALL fail as host-stopping before input serialization. Registration
SHALL preserve metadata-only mode/static-capability HostIncompatible precedence;
otherwise compatible registration, including idempotent replay, SHALL fail as
stopping before mutation or fingerprint-conflict/success. Existing registered-
definition handle lookup on an already-resolved registry SHALL remain a passive
identity lookup, with no registration, user callback, DI use or owned work.

In Closed before Stopping, accepted instances SHALL retain ordinary live instance-
handle acquisition (GetInstanceAsync), snapshot,
state and output queries, new output waits/pins, cancellation/termination commands,
event ingress, delays/timers, retries/resource grants/yield continuations and
retention behavior. They MAY execute new accepted-instance attempts, notify and
commit normally. Closed itself SHALL NOT cancel anything or seal these producers.
Existing retention/not-found races and explicit per-instance commands/token
cancellation SHALL retain their normal semantics; no unbounded drain is guaranteed.

From Stopping, original-ID absence/retirement and identity/state-type mismatch
checks SHALL preserve precedence using metadata only. Otherwise the following new
live operations SHALL fail as host-stopping before work, pins or mutation:

- GetInstanceAsync/live instance-handle acquisition: acquiring a runtime handle/pin can create work.
- Snapshot query: mapping/inspection can invoke runtime or codec work.
- State query: extraction can use codecs/dependencies.
- Output query, including terminal output: decoding can run user/dependency work.
- Output wait: it creates a pin, waiter or decoding work.
- Cancellation/termination: it can dispatch callbacks, enter a lane or commit.
- Event ingress: it can invoke handlers, resume work or commit.

Already-admitted operations, including those admitted during Closed, SHALL finish
with their normal result/error and remain joined. No new accepted-instance attempt
SHALL enter after Stopping; only already-admitted work and required fences/cleanup
SHALL continue. Shutdown SHALL NOT expire a key, replace an ID, prove an accepted
start never ran or grant effect-safe replay. Open/Closed accepted-instance retention
behavior and detached caller values SHALL remain unchanged. These six additions
SHALL add the host lifecycle precondition without rewriting ordinary open-host rules.

A settlement wait on an already-issued ephemeral handle SHALL remain a passive,
observer-local operation during Closed and Stopping. It SHALL not enter a runtime
lane, use DI, produce work, acquire a payload pin or count as a host join obligation.
It SHALL not cancel the workflow or stop coordinator, nor wait on itself as an
obligation. The ordinary new-live-operation rejection rules still apply to output
waits and queries; this settlement exception SHALL not reopen those operations.

#### Scenario: ApplicationStopping precedes every hosted stop
- **WHEN** the stopping token is cancelled but no engine hosted/public StopAsync has run
- **THEN** only starts/replays/compatible registrations are closed, no shutdown cancellation is queued, and accepted work continues with ordinary operations and producers

#### Scenario: Accepted work finishes naturally while Closed
- **WHEN** an accepted physical attempt finishes between admission closure and Stopping
- **THEN** it can commit and deliver its normal result without a host-requested cancellation

#### Scenario: An event reaches a waiting accepted instance while Closed
- **WHEN** ingress supplies a valid event after ApplicationStopping but before engine stop
- **THEN** normal dispatch can satisfy the wait, resume the accepted workflow and commit completion

#### Scenario: A retry or delay resumes while Closed
- **WHEN** an accepted instance's retry backoff or delay timer becomes ready in Closed
- **THEN** its continuation can admit the next accepted-instance attempt and complete normally; the host stopping token alone does not cancel or seal it

#### Scenario: A new output waiter arrives during drain
- **WHEN** a caller starts an output wait on a retained accepted instance while Closed
- **THEN** the normal waiter/pin is admitted, observes normal completion or local cancellation and remains owned if Stopping later begins

#### Scenario: A noncooperative first step holds a start reservation
- **WHEN** close races a pre-handle start running its first physical step and holding its key's reservation
- **THEN** admission closes independently of the reservation, and the initialized start remains owned and can return Accepted while Closed after its first step finishes
- **AND** only a later Stopping phase cancels remaining work or aborts a still-unaccepted start

#### Scenario: A same-key caller waits when admission closes
- **WHEN** a start is waiting for the reservation of an already initialized start using the same key, and admission closes before the reservation clears
- **THEN** the initialized owner may return Accepted during Closed
- **AND** the waiting caller rechecks admission when the reservation clears and fails as host-stopping, subject to ordinary cancellation and error precedence, without running Init or returning a replay or conflict

#### Scenario: A queued start has not initialized
- **WHEN** a start admitted before close reaches initialization after Closed
- **THEN** no Init/business step runs and the queued start releases its admission with the authoritative original cancellation/error or host-stopping result

#### Scenario: An initialized pending start completes during Closed
- **WHEN** initialization admission won before close and its first step finishes during Closed
- **THEN** the pending start proceeds normally and returns Accepted once; awaiting pending starts during drain does not produce host-stopping merely because close occurred

#### Scenario: Acceptance races Stopping
- **WHEN** accepted publication and entry to Stopping contend at the same visibility boundary
- **THEN** acceptance either wins once and the workflow is separately cancelled if still active, or Stopping wins while unaccepted and owning-lane abort preserves authoritative original errors/cancellation and physical ownership

#### Scenario: A retired handle is queried on a stopping host
- **WHEN** the old handle's original ID has retired before a query in Stopping or Completed
- **THEN** its typed not-found still names that ID; an otherwise valid retained handle reports host-stopping before any decoding, and no replacement ID is addressed

#### Scenario: A new settlement observer enters during Stopping
- **WHEN** an accepted instance's physical work is still pending and its existing handle receives a settlement call after Stopping
- **THEN** only the local observer waits for that receipt; it introduces no host obligation and cannot prevent StopAsync from reporting Completed once real work settles

### Requirement: Completed ephemeral host shutdown proves host-wide quiescence
Completed SHALL require stable zero host-owned quiescence obligations after every
producer is sealed: admitted registrations/queued starts, commands/queries/waits and execution
turns; physical root/branch/item attempts and capacity release; retry/resource/yield
continuations; first cancellation dispatches and their handlers; entered workflow,
step-timeout and stuck-step timer callbacks and dispatch; retention sweeps and all
commit/notification/cleanup handoffs.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

A successor SHALL acquire ownership before
its predecessor releases it. Pre-existing output waiters SHALL keep their pins until
their normal detached terminal result or local cancellation. Runtime cancellation
and provisional abort SHALL preserve existing immutable workflow terminal states.

Stopping SHALL request cooperative cancellation, cancel scheduled producers and
prevent new Init/business-attempt admission from queued retries or resource grants, while
allowing required owning-lane terminal fences and cleanup to finish. Disposed timers,
an empty instance registry, logical terminal status and a snapshot of replaceable
WhenSettled tasks SHALL NOT prove completion. An entered callback/dispatcher/sweep
SHALL be joined; any late rejected trampoline SHALL only check the sealed gate and
return without engine/dependency access, rearming, notification, ownership or commit.
No owned user callback, dependency use or late commit SHALL occur after Completed.
An invocation whose own initialization/attempt admission won the applicable gate
(Closed for new initialization, Stopping for already-initialized or accepted work) SHALL remain
owned even if its user body begins or returns later; user code SHALL NOT
run under the visibility lock to manufacture wall-clock ordering. Stop observers
and the coordinator's root reference SHALL NOT count as join obligations or wait
for themselves; their resources SHALL be observer-local and all dependency-using
cancellation/sealing/handoff jobs SHALL be accounted independently.

After Completed and before owner disposal, no engine path SHALL create owned work, touch DI dependencies,
invoke user code, arm timers, dispatch notifications/diagnostics or commit. All
new live instance operations listed above SHALL still fail as host-stopping, even
for retained terminal data. Only pure argument/token and immutable identity/error
checks, passive registered-definition handle lookup on an already-resolved registry,
reading previously detached caller-owned values and returning the cached detached
Completed result SHALL remain available. Repeated stop's Completed fast path SHALL
allocate no observation timer/registration, restart no producer and emit no diagnostic.
Retained metadata SHALL remain frozen until owner disposal; no retention sweep SHALL
resume. Disposal MAY release already-joined internal storage and application-owned
dependencies but SHALL NOT start engine work. Caller use of detached data is outside
engine-owned work; it SHALL NOT imply a live query or service-resolution permission.

Returning an already-issued instance handle's completed settlement receipt SHALL
also remain available after Completed and after correct owner disposal. It SHALL
perform only immutable/local token/proof checks and return success without DI,
codec, provider, user code, engine ownership, timers, diagnostics or commits. A
pre-cancelled token SHALL still produce local cancellation. Disposing an owner
without a completed join SHALL not itself manufacture settlement proof. The
receipt concerns only that instance's owned work, not other instances, arbitrary
client queries, detached child processes or disposal of the root provider.

#### Scenario: A cancellation request is only logically terminal
- **WHEN** an instance has reached Cancelled or TimedOut but its physical step still runs
- **THEN** shutdown remains incomplete and holds physical ownership until that body and its capacity-release continuation finish

#### Scenario: Timer disposal races entered work
- **WHEN** shutdown disposes a timer whose callback/dispatch or retention sweep already entered
- **THEN** join waits for that callback and its final handoffs; a later rejected timer trampoline cannot create work after Completed

#### Scenario: Final notification hands work to another owner
- **WHEN** a terminal commit wakes an admitted output waiter or schedules cleanup
- **THEN** ownership transfers before prior release and Completed cannot appear in a transient zero-count gap

#### Scenario: A caller reads after Completed
- **WHEN** a caller requests a new live instance-handle/snapshot/state/output/wait/command/ingress operation after Completed
- **THEN** metadata-only not-found/mismatch precedence applies, otherwise host-stopping occurs without DI/codec/user work, pins, timers or commits; previously detached values and passive registered-handle identity remain readable

#### Scenario: Stop is observed again after Completed
- **WHEN** a valid noncancelled caller repeats StopAsync before owner disposal
- **THEN** it receives the detached cached Completed result without new owned work, timers, token registrations, diagnostics, callbacks or commits

#### Scenario: An issued handle is used after Completed and disposal
- **WHEN** a caller invokes settlement on an original accepted handle after successful host join and subsequent owner disposal
- **THEN** the completed receipt returns without dependency access, new work or an ObjectDisposed failure; ordinary live output/query operations remain unavailable

### Requirement: Incomplete ephemeral host shutdown preserves truthful ownership
DeadlineElapsed, ObservationCancelled and ShutdownFaulted SHALL be explicit incomplete
reasons in the closed result.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Its PendingWorkCount SHALL be a detached nonnegative
count of outstanding host quiescence obligations, not unique physical bodies,
threads, retained instances or bytes; Incomplete SHALL retain at least one actual
or faulted proof obligation. An accounting/sealing fault SHALL retain such an
obligation and fail closed rather than manufacture zero. Results SHALL retain no
runtime payloads, callbacks, caller tokens or unbounded observation history.

Cancellation signalling SHALL run as owned asynchronous work, without executing
application handlers inline on a stop/host/system-timer caller or under a lifetime
lock. Join SHALL retain the first cancellation/handler task, including linked-token
propagation and registration disposal; a repeated CancelAsync returning early SHALL
NOT prove earlier handlers finished. A blocked handler SHALL keep ownership and
allow independent finite observers to report Incomplete. Throwing callbacks SHALL
be contained and observed, allow other instances to proceed and permit Completed
only once all required terminal fences and actual remaining work settle. Logical
fencing, a deadline or an incomplete result SHALL never release still-owned capacity
or prove external physical stop.

The existing orca.lifecycle.events instrument SHALL report bounded best-effort
host-shutdown diagnostics with origin host-shutdown, durable=false and fixed event
names shutdown-incomplete, shutdown-fault, shutdown-callback-failed or
shutdown-abortive-disposal. It SHALL add no instrument, identity/payload/key/exception
metric label or dependency, and diagnostic failures SHALL be contained.

#### Scenario: One cancellation callback blocks indefinitely
- **WHEN** a callback does not return although its source reports cancellation requested
- **THEN** the callback remains an owned obligation, a second CancelAsync completion is not a join proof, and a finite observer can return Incomplete without releasing services or slots

#### Scenario: A callback throws and its work actually settles
- **WHEN** an owned callback throws while other instances still need cancellation
- **THEN** the fault is contained/diagnosed, other instances continue, and Completed remains possible only after every obligation and required fence finishes

#### Scenario: Accounting loses a producer-seal proof
- **WHEN** an unexpected shutdown coordination fault prevents proving stable quiescence
- **THEN** every observation returns Incomplete(ShutdownFaulted) with the retained proof obligation; apparent empty runtime data cannot turn it into Completed

### Requirement: Repeated ephemeral host shutdown observes one irreversible stop
All stop observers SHALL join one host-scoped irreversible operation.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

Validation and
pre-admission cancellation SHALL follow the surface contract. After admission, local
cancellation or monotonic timeout SHALL only detach that observer and its timer/
registration; it SHALL NOT reopen admission, cancel another observer or discard shared
cleanup authority. At an observation boundary, accounting fault SHALL win; otherwise
stable completion SHALL win; otherwise observer cancellation SHALL win over elapsed
budget. A later observer SHALL be able to see Completed when previously stuck work
actually returns, unless a retained coordination fault still prevents proof.
Separate root providers SHALL have independent open/stop state. Repeated observations
SHALL not accumulate stored results, completed observer lists, token registrations
or history/tombstone records.

#### Scenario: One of two observers cancels
- **WHEN** two callers observe a shared stop and one cancels after admission
- **THEN** only that caller receives Incomplete(ObservationCancelled); the other and the shared join continue with admission closed

#### Scenario: A deadline and physical completion race
- **WHEN** stable settlement and a deadline or local cancellation contend at the observation boundary
- **THEN** Completed wins if the stable-zero proof already holds; otherwise the exact incomplete reason follows the documented cancellation-before-deadline precedence

#### Scenario: A fresh host is created after another host stops
- **WHEN** the application builds a distinct root provider with the same definitions and options
- **THEN** its lifetime is independent and open; an earlier host's stop cannot cancel or close it

### Requirement: Ephemeral physical settlement is independently observable
A settlement receipt SHALL complete successfully exactly when the accepted
instance is terminal and every owned physical attempt, cancellation callback,
pending commit and continuation has definitively finished, including final
ownership handoffs.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

This SHALL be a monotonic proof under the same visibility
protocol used by terminal retention; transient zero-count or nonterminal idle
states SHALL not complete it. Existing internal WhenSettled task epochs SHALL
not be exposed unconditionally because a waiting nonterminal can have no owned
work. Once true, no new owned instance work SHALL enter except rejected stale
trampolines that cannot use dependencies or commit.

Observers SHALL subscribe before an authoritative recheck and complete without
polling. They SHALL hold neither a physical-work/host lease nor a payload pin.
Caller cancellation SHALL release only observer-local registrations; it SHALL not
cancel work, mutate the receipt or affect other observers. Retirement is an
already-settled success for existing receipts; it SHALL not require retaining
payloads, original exceptions, services or unbounded global ID tombstones.
Settlement SHALL not wait for unrelated query pins or retirement cleanup success,
and SHALL not depend on their diagnostics. It is not proof of whole-host quiescence.

An unaccepted provisional start SHALL publish neither a handle nor a receipt;
its physical abort remains host-owned until settled. Applications that have no
accepted handle SHALL retain step-owned/external resources using their own
physical-work owner or a successful host-wide StopAsync, not infer settlement
from a thrown/cancelled start. Fire-and-forget application work or child processes
not joined by the step are outside engine physical-settlement proof.

#### Scenario: Nonterminal waiting has zero owned work
- **WHEN** an accepted instance is waiting on an event/delay with a transient zero physical count
- **THEN** settlement remains pending until actual terminality and final physical handoffs are both proven

#### Scenario: Timeout finishes before the physical attempt
- **WHEN** a noncooperative root/branch/item body outlives its timeout
- **THEN** output unavailability may be observed first but settlement waits for that body, callbacks and capacity/commit continuations

#### Scenario: One settlement observer cancels
- **WHEN** one observer cancels while a second observer and workflow remain active
- **THEN** only that observer cancels and releases its local registrations; neither the workflow nor the shared receipt is cancelled

#### Scenario: Terminal notification races subscription
- **WHEN** final settlement occurs before, during or immediately after observation registration
- **THEN** subscribe/recheck produces one successful completion without polling or a missed notification

#### Scenario: A provisional start aborts without returning a handle
- **WHEN** initialization succeeded but start cancellation, a later exception or Stopping prevents accepted publication while physical work remains
- **THEN** no public settlement handle is fabricated; the existing abort fence and host join retain all work until physical settlement in both retention modes

### Requirement: Durable state reads distinguish checkpoint absence
For a durable `GetStateAsync<TState>` query using the bound state type, an absent checkpoint followed by an existing instance projection SHALL raise `WorkflowStateUnavailableException` with code `WF-STATE-UNAVAILABLE` and the instance identity.

#### Scenario: Contract checks across all cases
- **WHEN** checking a management operation or observation against this requirement
- **THEN** verify every applicable constraint below across all cases, including those without a separate example

On the absent-checkpoint path, a missing projection SHALL raise `WorkflowInstanceNotFoundException`. The requested type SHALL be validated first. Present checkpoints SHALL retain existing validation and detached decoding. Provider errors, cancellation and invalid checkpoint format or payload SHALL retain their own outcomes.

#### Scenario: A durable instance has no committed root state
- **WHEN** a correct-type query observes no checkpoint for an existing durable instance, including a pending start, a failed initialization, or a deadline before committed state
- **THEN** the state query raises `WorkflowStateUnavailableException`, and callers can use `GetSnapshotAsync` to inspect lifecycle status

#### Scenario: First state commits during the absence check
- **WHEN** a state read observes no checkpoint and the first checkpoint commits before the existence read returns an existing instance
- **THEN** the query reports the observed state absence and a subsequent query can return a detached copy of the committed state

#### Scenario: No projection exists for a retained handle
- **WHEN** the state read finds no checkpoint and no projection for the handle's instance
- **THEN** it raises `WorkflowInstanceNotFoundException`

### Requirement: Stop requests bind the active dispatch and owner
`RequestCancellationAsync` SHALL be cooperative and idempotent with `Requested`, `AlreadyRequested`, and `AlreadyTerminal`. `TerminateAsync` SHALL fence progression immediately with `Terminated` or `AlreadyTerminal` and SHALL apply definite cleanup or resource quarantine. Neither operation SHALL reopen an immutable terminal state or treat termination as proof external work stopped.

#### Scenario: Control requests across hosts
- **WHEN** a host requests cancellation or termination
- **THEN** control requests SHALL pass through the same serialization authority as dispatch and result acceptance
- **AND** a durable request from another host SHALL be retained with recoverable delivery and ordered against the owner’s commits
- **AND** an intent alone SHALL NOT satisfy the public reply.

#### Scenario: Single instance is terminated
- **WHEN** a caller invokes terminate on an explicit instance handle
- **THEN** progression is fenced through the owning runtime lane with no redundant confirmation, broad-operation overload, or unsafe lease release

#### Scenario: Live cooperative cancellation crosses hosts
- **WHEN** host B requests cancellation during a step on A, including a protected PostgreSQL step, and a notification is missed
- **THEN** the request SHALL prevent further business admission and success, commit CancellationRequested before returning Requested for active work, and reach the body token through recoverable observation
- **AND** while that step remains known live and no overriding stop wins, the status SHALL remain CancellationRequested, repeat requests SHALL return AlreadyRequested and a rollback SHALL be allowed to settle

#### Scenario: A submission outlives its step
- **WHEN** the step returns after cancellation but its protected submission can still reach an external resource
- **THEN** the owner SHALL transfer the exact unresolved obligation to capacity-reserving quarantine before Cancelled, leave the successor queued and require trusted stop or an effective resource fence before release

#### Scenario: A request races a terminal decision
- **WHEN** a terminal decision wins before a competing request
- **THEN** the requester SHALL observe AlreadyTerminal after publication, with no second decision or changed outcome

Durable dispatch admission SHALL establish a bounded activity window in provider time. Only the original supervising runtime observing that exact live dispatch, observing controls and relaying stop requests SHALL renew the unexpired window, independently of grant renewal. Activity SHALL NOT restore revoked execution authority. Pending observations SHALL have a durable wake and a recheck under serialization. Local ephemeral activity SHALL be known through actual return.

#### Scenario: A worker disappears without a workflow deadline
- **WHEN** the dispatch is revoked, cancellation is pending and the supervisor never reports return
- **THEN** independent proof of process death or an expired activity window SHALL permit logical cancellation once the exact disposition is safe
- **AND** expiry without proof SHALL leave physical stop unknown and uncertain protected work quarantined even if the paused worker resumes

#### Scenario: A reachable worker loses only its execution grant
- **WHEN** takeover fences an active result while the original supervisor keeps reporting live rollback
- **THEN** the new owner SHALL retain CancellationRequested until exact return, confirmed death, subsequent loss of contact or a higher priority decision, without accepting a stale result

### Requirement: Stop and deadline elections follow a single order
Both engines SHALL honor an already elected final decision through cleanup. Otherwise at each serialized decision a due workflow deadline SHALL precede newly presented stop, success or step timeout decisions. Before that deadline, termination SHALL be able to escalate pending cooperative cancellation. A durable owner SHALL persist a winning final decision before deferred cleanup. Only the terminal commit SHALL expose the final status, lifecycle fact and downstream notice.

#### Scenario: Cancellation before terminal publication
- **WHEN** the engine accepts cooperative cancellation
- **THEN** an accepted cancellation SHALL suppress ordinary results, merges, retries and any step timeout not yet elected, including one already due
- **AND** it SHALL retain the workflow deadline and its effective wake until a final election.

#### Scenario: Closing admission and cleanup
- **WHEN** the engine accepts cancellation or elects termination or workflow timeout
- **THEN** the engine SHALL close business admission and resolve owned waits, timers, pending capacity and exact resource obligations before terminal visibility
- **AND** forced termination and workflow timeout SHALL fence active work without joining uncooperative bodies.

#### Scenario: An ignored cancellation precedes a step timeout
- **WHEN** a cancellation is accepted at time 4, the sole step attempt expires at time 5 while still live and no workflow deadline is due
- **THEN** the engines SHALL preserve CancellationRequested without failure or retry, including across durable takeover and on recovery with the unelected timeout overdue

#### Scenario: A step timeout was already decided
- **WHEN** the step timeout was elected first and cancellation arrives
- **THEN** an elected final failure SHALL stand, otherwise the owner SHALL suppress pending retry and track the fenced body separately without treating it as a live rollback

#### Scenario: A deadline overtakes a noncooperative cancellation
- **WHEN** a workflow deadline arrives during pending cooperative cancellation with no final decision
- **THEN** the owner SHALL elect TimedOut, signal the attempt and suppress retry and merge even at exact equality with a step deadline
- **AND** a blocked cleanup SHALL delay terminal visibility without reopening admission

#### Scenario: Force stop and caller cancellation
- **WHEN** an observer cancels its own output wait and an operator later terminates the active instance before its deadline
- **THEN** the observer SHALL affect only its own wait and termination SHALL fence the attempt at the next atomic decision and return Terminated after publication without waiting for the body

#### Scenario: A query times out privately
- **WHEN** a database budget cancels its query while the engine attempt token is active under a configured retry policy
- **THEN** both engines SHALL classify the error as a business failure eligible under that policy without fabricating a workflow cancellation or a pump failure

### Requirement: Operators inspect failure episodes within authorized scope
The privileged Durable provider surface SHALL support bounded filtered queries and single-episode lookup by stable identity. It SHALL provide disposition, revision, attempts, timestamps, reason, binding and resolution history with safe defaults. It SHALL enforce independent permissions for metadata, protected details, redrive and resolution on every call. Public workflow handles SHALL expose no such commands.

#### Scenario: A restricted operator reads an episode
- **WHEN** an operator has only metadata permission
- **THEN** the operator sees only scoped redacted metadata, cannot inspect payloads or modify records and cannot infer another scope's existence from a cursor or identifier

### Requirement: Administrative commands have one audited outcome
A command SHALL name one exact delivery, failure generation, store incarnation, expected revision, actor scope, reason and idempotency key. It SHALL atomically compare and record one authorized outcome with immutable audit evidence. An identical authorized retry SHALL return its original receipt before checking current episode state. Changed reuse SHALL conflict. Resolve SHALL close the episode with a recorded reason without delivery, workflow mutation or physical deletion.

#### Scenario: Two operators and a lost response
- **WHEN** redrive and resolution race on the same revision and the winning operator loses the response
- **THEN** exactly one state transition commits, a replay returns the original result and a changed request cannot reuse the key

#### Scenario: A repaired delivery fails again
- **WHEN** the new generation exhausts its own bounded attempts
- **THEN** a distinct open episode retains earlier evidence and a command for the earlier generation cannot close it

#### Scenario: Resolution before binding
- **WHEN** an authorized operator resolves an unbound poisoned obligation while a binding is attempted
- **THEN** exact delivery and route or intent revisions serialize the winner under maintenance authority without a fabricated instance grant or cancellation of an independent start

### Requirement: Durable operational sweeps use a host-owned inactivity threshold
The Durable host SHALL use `OperationalSweepInterval` for its periodic operational and scoped reservation maintenance cycle. It SHALL apply `StuckDetectionThreshold` consistently to hosted operational statistics and corresponding diagnostics. Preserve MG-040 detection duties, explicit query thresholds and independent maintenance eligibility checks.

#### Scenario: Two hosts observe the same inactive instance
- **WHEN** two hosts use different thresholds and observe a nonterminal instance whose inactivity lies between them
- **THEN** each hosted observation SHALL reflect its own threshold and identify the threshold in stuck diagnostics
- **AND** the threshold alone SHALL NOT cancel, fence, retry, release, quarantine or advance the instance

#### Scenario: An explicit statistics request supplies a different threshold
- **WHEN** an operator provides a valid threshold in a direct statistics request
- **THEN** the explicit value SHALL govern that request without changing later hosted sweeps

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

### Requirement: Trusted confirmation reports the committed provider outcome during owner contention

For InMemory, PostgreSQL and SQL Server, the Durable recovery service SHALL preserve the existing stop confirmation result precedence and at-most-once capacity release. A call that wins a verified release SHALL return `Released` when only workflow publication is blocked by an execution owner and durable recovery is established. An eligible replay SHALL return `AlreadyConfirmed` even before publication. Confirmation SHALL confer no execution authority.

#### Scenario: A live worker holds the grant after suspension

- **WHEN** the worker has committed quarantine and still holds the execution grant while a trusted caller releases the original complete ticket group
- **THEN** the winning call returns `Released` before the worker yields and the pool reflects exactly one release
- **AND** the workflow checkpoint may still report quarantine while repair is pending
- **AND** Owner contention alone SHALL NOT exhaust the workflow version retry budget, trigger a second release or require the owner to yield before either call returns.

#### Scenario: Two callers observe the same accepted confirmation

- **WHEN** another eligible request uses the same or a fresh unused ID for that token while publication is pending
- **THEN** it returns `AlreadyConfirmed` without rebinding the winning ID, releasing another ticket or advancing dependent work
- **AND** an ID already accepted for another token instead returns `ConfirmationConflict`

#### Scenario: Uncertain acknowledgement followed by replay

- **WHEN** cancellation, timeout or connection loss interrupts the reply after the provider commits
- **THEN** the committed release and repair duty survive and retrying the same ID and token returns `AlreadyConfirmed` from accepted evidence
- **AND** a caller lacking proof of acceptance cannot infer success from elapsed time, an idle pool, a busy owner or a failed read

#### Scenario: Confirmation has no qualifying commit

- **WHEN** an unused ID targets a live lexical obligation, a normally released token or a missing token
- **THEN** live ownership returns `NotConfirmable` and normal release or absence returns `TokenNotFound` under the existing precedence
- **AND** an unaccepted request never creates a confirmation receipt or an owner repair duty
