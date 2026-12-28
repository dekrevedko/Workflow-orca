# 17. Selected-Mode Capability and Signature Matrix

Status: **normative first-release baseline**. The Section 7B messaging and workflow-catalog
amendment is approved and synchronized. The [readiness notes](../production-readiness.md) track
source qualification and published releases. The
[Review E remediation and Phase 00 status](../review/developer-facing-interface-v1-simplification-review-e-remediation-and-phase-00-status-2026-07-19.md)
records the earlier planning checkpoint.
The approved root-only fan-out boundary remains recorded in the
[root-only fan-out decision and final revalidation](../review/developer-facing-interface-v1-root-only-fan-out-decision-and-revalidation-2026-07-19.md).

This document is the single public authoring, compiler, package, and concurrency contract
shared by `reshape-developer-facing-interfaces` and `add-runtime-concurrency-limits`. Source,
tests, samples, task plans, or review fixtures that conflict with it are non-conforming. OrcaCore
publishes prereleases. Superseded provisional members are deleted rather than aliased, deprecated, or
left as placeholders.

## 17.1 Selected-mode capability matrix

`Portable` means the authored business meaning is the same in both engines. Durable mode may
persist state, timers, waits, and admission obligations without introducing another authoring
member. A mode-first builder exposes only capabilities implemented by every supported host for
that mode.

| Capability | Ephemeral workflow | Durable workflow | First-release contract |
|---|---|---|---|
| Typed input, state, and output | Portable | Portable | `Init<TInput>` creates private state; `End<TOutput>` atomically commits typed output plus optional fixed `WorkflowOutcomeName`. Resultless workflows use one-arity definitions/references. |
| Named business step | Portable | Portable | `Then<TStep>()`; host DI creates the step. `StepExecutionContext` supplies stable logical-operation identity. |
| Lambda step body | Ephemeral only | Absent | Both overloads return `ValueTask`; synchronous work returns `ValueTask.CompletedTask`. No public void-return `Action<StepContext<...>>` can bind an `async void` body. Durable definitions require named step types. |
| Root `If` and root `While` | Portable | Portable | Structured, deterministic control flow. |
| Nested `If` | Portable | Portable | Available in branch, item, conditional, loop, and leased-scope bodies. |
| Nested `While` | Absent | Absent | Deferred; `While` is root-sequence only in v1. |
| Root `Parallel(...).WhenAll(...)` | Portable | Portable | Fixed isolated root branches; waits for every terminal branch; success merge runs only if all succeed. |
| Root `Parallel(...).WhenAllOutcomes(...)` | Portable | Portable | Waits for every terminal root branch and merges ordered success/failure outcomes; a following root `If` decides business acceptance. Ancestor cancellation/deadline suppresses the merge. |
| Nested `Parallel` | Absent | Absent | Deferred with every other nested fan-out shape; no conditional/loop, branch, item, or leased builder exposes it in v1. |
| `WhenFirst` | Absent | Absent | Deferred until winner, loser cancellation, residual-work, and lease semantics are approved together. |
| Root `ForEach(...).WhenAll*` | Portable | Portable | One finite item snapshot commits per scope; explicit item bound and optional node concurrency cap; stable item-index ordering. Durable mode commits before item admission. |
| Nested `ForEach` | Absent | Absent | Deferred to keep the first-release state/limit model bounded. |
| Shared `Subscribe` and subscription `Wait` | Process-local | Durable | EV-070–072 and the typed subscription amendment. |
| Structural `Wait` | Portable | Portable | Payloadless/typed `WorkflowEventContract` descriptor plus correlation selector. Durable mode may buffer before registration, evict a parked wait, and later rehydrate it; residency is host policy, not workflow meaning. |
| Dynamic `StepResult.WaitForEvent` | Portable | Portable | Payloadless/typed descriptor form retained only when a business step must select the event after it runs. Structural `Wait` remains preferred. |
| Workflow-authored `Publish` | Absent | Durable sequential root, nested, branch, item, and leased builders | Payloadless/typed descriptor plus correlation/payload selectors; workflow progress and the transport-neutral external outbox event commit atomically. |
| Durable event ingress | Absent | Durable hosting only | `IWorkflowEventIngress` accepts one self-routing envelope using direct, correlation, definition-fanout, subscriptions or exact-definition start-or-deliver routing and returns a closed acknowledgement-safe result. |
| `Delay` | Portable | Portable | Durable mode persists the timer. |
| `WaitLong` | Removed | Removed | No alias or tombstone. Durable `Wait` is cold-capable automatically. |
| `Yield` | Removed | Removed | No author control intent. The runtime owns internal execution quanta and checkpoint scheduling. |
| `CompleteWithin` | Portable | Portable | Bounds the whole workflow from start, including queueing, retries, delays, waits, and cleanup decision; durable deadline is persisted. |
| `WithStepTimeout` | Portable | Portable | Bounds one step attempt. It is runtime orchestration, not a Polly policy. |
| `ContinueAsNew` | Absent | Durable root only | Unconditional/perpetual generation terminal returning `DurableWorkflowCompletionBuilder<TInput>`; valid only at a quiescent root after every lexical resource scope has exited. Conditional finite rollover is deferred. |
| Public child-workflow members | Absent | Absent | `RunChild`/`RunChildren` are deferred public APIs. `OrcaCore.Dag` uses an internal child-start/join protocol. |
| Public external-job composite | Absent | Absent | `RunExternalJob` is deferred. A typed durable step may make a bounded idempotent create-or-observe call using `StepOperationId`, then use normal `Wait`. |
| Durable resource lease | Absent | Durable root, root-nested `If`/`While`, and independent durable root-`Parallel` branch/root-`ForEach` item bodies | Scoped-only `AcquireResources(request, body)` when no live ancestor lease exists. A leased body exposes sequencing, nested `If`, `Wait`, and `Delay`, but no fan-out, nested acquisition, or `ContinueAsNew`. Retryable ambiguity remains capacity-reserving `AmbiguousHeld`; quarantine occurs only before progress from an ambiguous exit/terminal path. |
| Ordinary named step resource | Host-local | Host-local or distributed on capable stores | One normalized requirement per occurrence. Reject unsupported scope before work. |
| Named transient pool | Ephemeral only | Absent | Host-local capacity identified by `TransientPoolName`; never confused with a durable lease. |
| Saga | Absent | Absent | Deferred and documented as future work; no public builder, definition, adapter, or placeholder member ships in v1. |
| DAG planning | Separate `OrcaCore.Dag` project | Separate `OrcaCore.Dag` project | Typed immutable DAG input, node references, dependency mapping, and validation. V1 makes no visualization promise. |
| DAG execution | Absent | Durable child instance per node | Runtime-owned progression; no caller-owned ready/completed sets and no public `RunChildren`. |
| Definition-wide retry | Absent | Absent | Deferred. Step retry remains structured and bounded. |
| Management and typed state | In-memory implementation | Durable implementation | Typed snapshot/state/output queries, mode-specific typed output wait (MG-003), cancellation request, and termination only. Instance enumeration/bulk query plus pause/resume/retry/archive/purge are deferred public operations. |
| Persistence/restart recovery | Absent | Durable only | Requires a durable store. In-memory durable hosting is development/test-only. |

V1 concurrency is bulk-synchronous fork-join. Root fan-out scopes compose sequentially without
bound: each join returns the root builder and each merge replaces `TState`. Data-dependent fan-out
is authored as successive stages separated by one barrier per stage, with intermediate results
materialized in parent state and therefore subject to state and payload budgets.

Heterogeneous per-group work is authored by emitting one tagged item per `(group, unit)` pair and
dispatching on the tag in the item body. This encoding is sanctioned only where flat item identity,
an authored item bound plus fixed encoded-value budgets, flat failure aggregation, a single
`MaxConcurrency`, and the absence of sequential dependency between groups are all acceptable. It
is not equivalent to nesting.

## 17.2 Approved public authoring signatures

The member names, parameters, staged return families, value/result shapes, and availability in
this section are the implementation and compile-fixture baseline. The normative companion
[`17-public-authoring-contract.cs`](17-public-authoring-contract.cs) expands every workflow
authoring family to valid C# with concrete receiver names and generic arities; it contains no
product implementation. A rename, additional overload, or equivalent provisional path requires
an explicit amendment to both artifacts first. Inline `TRootBuilder`, `TBranchScopeBuilder`, and
generic names beginning with `TSelected` or `TBuilder` are only compact semantic indexes into that
companion, never extra public types or permission to invent another member. In particular,
`TRootBuilder` in the fan-out signatures means a root receiver and never a nested-builder alias. If
an inline family and its concrete declaration ever differ, validation fails and neither may be
implemented until this baseline is reconciled and re-reviewed.

### 17.2.1 Strong values and execution context

```csharp
public sealed class DefinitionId : IEquatable<DefinitionId>
{
    private DefinitionId(Guid value);
    public Guid Value { get; }
    public static DefinitionId New();
    public static DefinitionId Parse(string value);
    public static bool TryParse(string? value, out DefinitionId? definitionId);
}

public sealed class DefinitionVersion : IEquatable<DefinitionVersion>
{
    public DefinitionVersion(int value);
    public int Value { get; }
    public static DefinitionVersion Initial { get; }
}

public sealed class EventContractVersion : IEquatable<EventContractVersion>
{
    public EventContractVersion(int value);
    public int Value { get; }
    public static EventContractVersion Initial { get; }
}

public sealed class EventName : IEquatable<EventName>
{
    private EventName(string value);
    public string Value { get; }
    public static EventName Create(string value);
}

public sealed class WorkflowOutcomeName : IEquatable<WorkflowOutcomeName>
{
    private WorkflowOutcomeName(string value);
    public string Value { get; }
    public static WorkflowOutcomeName Create(string value);
}

public sealed class AuthoredBranchId : IEquatable<AuthoredBranchId>
{
    private AuthoredBranchId(string value);
    public string Value { get; }
    public static AuthoredBranchId Create(string value);
}

public sealed class DagNodeId : IEquatable<DagNodeId>
{
    private DagNodeId(string value);
    public string Value { get; }
    public static DagNodeId Create(string value);
}

public sealed class ResourcePoolName : IEquatable<ResourcePoolName>
{
    private ResourcePoolName(string value);
    public string Value { get; }
    public static ResourcePoolName Create(string value);
}

public sealed class TransientPoolName : IEquatable<TransientPoolName>
{
    private TransientPoolName(string value);
    public string Value { get; }
    public static TransientPoolName Create(string value);
}

public sealed class StartIdempotencyKey : IEquatable<StartIdempotencyKey>
{
    private StartIdempotencyKey(string value);
    public string Value { get; }
    public static StartIdempotencyKey Create(string value);
}

public sealed class InstanceId : IEquatable<InstanceId>
{
    private InstanceId(Guid value);
    public Guid Value { get; }
    public static InstanceId Parse(string value);
    public static bool TryParse(string? value, out InstanceId? instanceId);
}

public sealed class CorrelationId : IEquatable<CorrelationId>
{
    private CorrelationId(string value);
    public string Value { get; }
    public static CorrelationId Create(string value);
}

public sealed class EventId : IEquatable<EventId>
{
    private EventId(string value);
    public string Value { get; }
    public static EventId Create(string value);
}

public sealed class WaitId : IEquatable<WaitId>
{
    private WaitId(Guid value);
    public Guid Value { get; }
    public static WaitId Parse(string value);
    public static bool TryParse(string? value, out WaitId? waitId);
}

public sealed class AuthoredLocation : IEquatable<AuthoredLocation>
{
    internal AuthoredLocation(string value);
    public string Value { get; }
}

public sealed class DefinitionFingerprint : IEquatable<DefinitionFingerprint>
{
    internal DefinitionFingerprint(string value);
    public string Value { get; }
}

public sealed class PayloadFingerprint : IEquatable<PayloadFingerprint>
{
    internal PayloadFingerprint(string value);
    public string Value { get; }
}

public sealed class StepOperationId : IEquatable<StepOperationId>
{
    private StepOperationId(string value);
    public string Value { get; }
    public static StepOperationId Parse(string value);
    public static bool TryParse(string? value, out StepOperationId? operationId);
}

public sealed class LeaseProtectionToken : IEquatable<LeaseProtectionToken>
{
    private LeaseProtectionToken(string value);
    public string Value { get; }
    public static LeaseProtectionToken Parse(string value);
    public static bool TryParse(string? value, out LeaseProtectionToken? token);
}

public sealed class StopConfirmationId : IEquatable<StopConfirmationId>
{
    private StopConfirmationId(string value);
    public string Value { get; }
    public static StopConfirmationId Create(string value);
}

public sealed class ResourcePoolOperationId : IEquatable<ResourcePoolOperationId>
{
    private ResourcePoolOperationId(string value);
    public string Value { get; }
    public static ResourcePoolOperationId Create(string value);
}

public sealed class ResourceGovernancePartitionId : IEquatable<ResourceGovernancePartitionId>
{
    private ResourceGovernancePartitionId(string value);
    public string Value { get; }
    public static ResourceGovernancePartitionId Create(string value);
}

public sealed class ReadOnlyStateSnapshot<TState>
{
    internal ReadOnlyStateSnapshot(TState value);
    public TState Value { get; }
}

public sealed record ForEachItemContext(int Index);

public sealed class EventEnvelope
{
    internal EventEnvelope(
        EventId eventId,
        WorkflowEventContract eventContract,
        CorrelationId correlationId,
        DateTimeOffset occurredAt,
        ReadOnlyMemory<byte> payload);
    internal EventEnvelope(
        EventId eventId,
        WorkflowEventContract eventContract,
        CorrelationId correlationId,
        DateTimeOffset occurredAt,
        ReadOnlyMemory<byte> payload,
        EventId? causationEventId);
    public EventId? CausationEventId { get; }
    public EventId EventId { get; }
    public WorkflowEventContract EventContract { get; }
    public CorrelationId CorrelationId { get; }
    public DateTimeOffset OccurredAt { get; }
    public TPayload GetPayload<TPayload>(WorkflowEventContract<TPayload> eventContract);
    public T GetPayload<T>(WorkflowSubscription<T> subscription);
}

public sealed class StepExecutionContext
{
    internal StepExecutionContext(
        InstanceId workflowInstanceId,
        StepOperationId operationId,
        int attemptNumber);
    public InstanceId WorkflowInstanceId { get; }
    public StepOperationId OperationId { get; }
    public int AttemptNumber { get; }
}

public sealed class StepContext<TState>
{
    internal StepContext();
    public TState State { get; }
    public void ReplaceState(TState replacement);
    public StepExecutionContext Execution { get; }
    public EventEnvelope? ResumedEvent { get; }
    public TimeProvider TimeProvider { get; }
    public ForEachItemContext? ForEachItem { get; }
    public ResourceLeaseExecutionContext? ResourceLease { get; }
}

public enum WorkflowDiagnosticSeverity
{
    Warning,
    Error
}

public sealed class WorkflowDiagnostic
{
    internal WorkflowDiagnostic(
        string code,
        WorkflowDiagnosticSeverity severity,
        AuthoredLocation location,
        IReadOnlyList<AuthoredLocation> relatedLocations,
        string message);
    public string Code { get; }
    public WorkflowDiagnosticSeverity Severity { get; }
    public AuthoredLocation Location { get; }
    public IReadOnlyList<AuthoredLocation> RelatedLocations { get; }
    public string Message { get; }
}

public sealed class Validation<T>
{
    internal Validation(
        T? value,
        IReadOnlyList<WorkflowDiagnostic> diagnostics);
    public bool IsValid { get; }
    public IReadOnlyList<WorkflowDiagnostic> Diagnostics { get; }
    public bool TryGetValue(out T? value);
}

public abstract class OrcaCoreException : Exception
{
    protected OrcaCoreException(
        string code,
        string message,
        Exception? innerException = null);
    public string Code { get; }
}

public sealed class WorkflowDefinitionException : OrcaCoreException
{
    internal WorkflowDefinitionException(
        IReadOnlyList<WorkflowDiagnostic> diagnostics);
    public IReadOnlyList<WorkflowDiagnostic> Diagnostics { get; }
}

public interface IStep<TState>
{
    ValueTask<StepResult> ExecuteAsync(
        StepContext<TState> context,
        CancellationToken cancellationToken);
}

```

Caller-created string-backed scalar names and IDs have private constructors and one public
`Create(string)` factory. `Create` rejects null, empty, whitespace, and leading/trailing
whitespace; it never trims or normalizes. Those types expose no public constructor, `New`,
`Parse`/`TryParse`, implicit conversion, raw-string overload, or construction alias.
`DefinitionVersion` rejects non-positive values. `DefinitionId.New()` never returns
`Guid.Empty`; `DefinitionId.Parse` rejects the canonical empty GUID with `ArgumentException`,
and `TryParse` returns `false` with a null result. `InstanceId`, `WaitId`, and `DagRunId` use the
same nonempty GUID parser rule. V1 does not invent different
per-name length constants and never silently truncates a value; a storage/transport adapter
rejects input that it cannot represent before committing it.
Equality and persistence are exact ordinal and case-sensitive where the underlying value is a
string. These contracts are immutable non-positional reference values with no `init`, `with`,
implicit primitive conversion, or parallel primitive overload. Consequently, `default` cannot
produce a non-null value that bypasses construction; every operation boundary still rejects
null. `InstanceId`, `WaitId`, `StepOperationId`, `LeaseProtectionToken`, and `DagRunId` are
runtime-created; they have canonical formatting and round-trip parsers/converters but are never
accepted as author-selected execution identity. `AuthoredLocation` and
`DefinitionFingerprint` and `PayloadFingerprint` are runtime/compiler-created opaque projections:
applications can compare,
log, and persist their `Value`, but cannot construct one or contribute arbitrary bytes.
`EventName`, `WorkflowOutcomeName`, `AuthoredBranchId`, `DagNodeId`, `ResourcePoolName`,
`TransientPoolName`, `StartIdempotencyKey`, `CorrelationId`, `EventId`, `StopConfirmationId`,
`ResourcePoolOperationId`, and `ResourceGovernancePartitionId` are caller-created through
their sole `Create(string)` factory.

Snapshots are detached by round-tripping through v1's fixed certified `System.Text.Json` codec
before an author selector sees them. The codec is not replaceable in v1 and has persisted format
ID `orcacore-json-v1`. Registration rejects unsupported/cyclic/polymorphic shapes that lack an
approved static contract. Certification proves that the same supported value graph, type,
member order, and collection enumeration order produce the same bytes, plus round-trip type
fidelity, detached copies, null behavior, and failure-before-commit. The closed sequence
representation is a JSON array declared as one-dimensional `T[]`, `List<T>`, `IList<T>`, or
`IReadOnlyList<T>` and materialized only as an array or exact `List<T>`. The closed map
representation is a JSON object declared as `Dictionary<string,T>`, `IDictionary<string,T>`, or
`IReadOnlyDictionary<string,T>` and materialized only as exact `Dictionary<string,T>`.
Enumeration/insertion order is semantic; authors normalize it when order is not business data.
All other declared/runtime collection shapes reject before commit. `ReadOnlyStateSnapshot<TState>` is a
runtime-created non-positional sealed wrapper with no public constructor or deconstructor. The
wrapper prevents replacing the runtime-owned reference; authors must still treat its `Value` as
immutable.

Each business-step attempt receives a codec-detached attempt-local copy of the last committed
root/branch/item state. Mutable state may be changed through `State`; immutable/value state is
replaced through `ReplaceState`. A successful winning attempt atomically commits its final copy.
A failed or timed-out attempt, including a token-ignoring late body, can mutate only its discarded
copy. A retry starts from the same last committed state. An ordinary timeout may therefore allow
a retry to physically overlap a token-ignoring late attempt, but only one attempt retains logical
commit authority. The late body's per-step throttle and transient-pool capacity remain occupied
until the physical body actually returns. A leased attempt is stricter: no overlapping in-process
retry starts while its prior body remains active; host-loss recovery may retry under the same
persisted lease obligation only with CR-018 stop or fencing evidence. Compile/build guards cover both mutable reference state and
immutable/value-state replacement.

One `StepOperationId` identifies one logical visit to one step. It remains unchanged across
attempt retry, step timeout reconciliation, replay, process replacement, expected-version
conflict, and competing drivers. A loop re-entry, another `ForEach` item, another branch,
or a new continue-as-new generation receives a new ID. `AttemptNumber` is the positive
retry-policy attempt coordinate, starts at one, and counts against `maxAttempts`; it is not a
physical CLR-dispatch count. Durable execution commits the operation ID, attempt coordinate,
optional absolute attempt deadline, and in-flight dispatch marker before dispatch. An uncertain
host-loss replay reuses the full coordinate and may redispatch physically without consuming another attempt, whether the host failed before
the dispatch was observed to start or after an external effect/lost response but before outcome
commit. Only a committed retry transition increments the coordinate. If recovery observes that
the persisted attempt deadline
already expired and no higher priority decision applies under CR-030, it records that same attempt as timed out without dispatch and then either commits
the next retry coordinate or exhausts the existing budget. With `maxAttempts == 1`, uncertain
redispatch therefore remains attempt one and never invents attempt two. `AttemptNumber` is
diagnostic and never an external idempotency key. Named external-effect adapters are certified to
use the current `StepOperationId`, store a request
fingerprint, and create-or-observe at most one logical effect. Side-effect-free structural
delegates, effect-driving closures, and truthful stop confirmation remain explicit author or
trusted-integration obligations; v1 does not claim the CLR can prove arbitrary code pure.

### 17.2.2 Staged workflow construction and typed completion

```csharp
EphemeralWorkflowInitBuilder<TState> Workflow.Ephemeral<TState>(
    DefinitionId definitionId,
    DefinitionVersion definitionVersion);

DurableWorkflowInitBuilder<TState> Workflow.Durable<TState>(
    DefinitionId definitionId,
    DefinitionVersion definitionVersion);

EphemeralWorkflowBuilder<TInput, TState>
    EphemeralWorkflowInitBuilder<TState>.Init<TInput>(Func<TInput, TState> createState);

DurableWorkflowBuilder<TInput, TState>
    DurableWorkflowInitBuilder<TState>.Init<TInput>(Func<TInput, TState> createState);

EphemeralWorkflowCompletionBuilder<TInput>
    EphemeralWorkflowBuilder<TInput, TState>.End();

EphemeralWorkflowCompletionBuilder<TInput>
    EphemeralWorkflowBuilder<TInput, TState>.End(WorkflowOutcomeName outcome);

EphemeralWorkflowCompletionBuilder<TInput, TOutput>
    EphemeralWorkflowBuilder<TInput, TState>.End<TOutput>(
        Func<ReadOnlyStateSnapshot<TState>, TOutput> output);

EphemeralWorkflowCompletionBuilder<TInput, TOutput>
    EphemeralWorkflowBuilder<TInput, TState>.End<TOutput>(
        Func<ReadOnlyStateSnapshot<TState>, TOutput> output,
        WorkflowOutcomeName outcome);

DurableWorkflowCompletionBuilder<TInput>
    DurableWorkflowBuilder<TInput, TState>.End();

DurableWorkflowCompletionBuilder<TInput>
    DurableWorkflowBuilder<TInput, TState>.End(WorkflowOutcomeName outcome);

DurableWorkflowCompletionBuilder<TInput, TOutput>
    DurableWorkflowBuilder<TInput, TState>.End<TOutput>(
        Func<ReadOnlyStateSnapshot<TState>, TOutput> output);

DurableWorkflowCompletionBuilder<TInput, TOutput>
    DurableWorkflowBuilder<TInput, TState>.End<TOutput>(
        Func<ReadOnlyStateSnapshot<TState>, TOutput> output,
        WorkflowOutcomeName outcome);

EphemeralWorkflowDefinition<TInput>
    EphemeralWorkflowCompletionBuilder<TInput>.Build();
Validation<EphemeralWorkflowDefinition<TInput>>
    EphemeralWorkflowCompletionBuilder<TInput>.TryBuild();

EphemeralWorkflowDefinition<TInput, TOutput>
    EphemeralWorkflowCompletionBuilder<TInput, TOutput>.Build();
Validation<EphemeralWorkflowDefinition<TInput, TOutput>>
    EphemeralWorkflowCompletionBuilder<TInput, TOutput>.TryBuild();

DurableWorkflowDefinition<TInput>
    DurableWorkflowCompletionBuilder<TInput>.Build();
Validation<DurableWorkflowDefinition<TInput>>
    DurableWorkflowCompletionBuilder<TInput>.TryBuild();

DurableWorkflowDefinition<TInput, TOutput>
    DurableWorkflowCompletionBuilder<TInput, TOutput>.Build();
Validation<DurableWorkflowDefinition<TInput, TOutput>>
    DurableWorkflowCompletionBuilder<TInput, TOutput>.TryBuild();

EphemeralWorkflowRef<TInput> EphemeralWorkflowDefinition<TInput>.Reference { get; }
EphemeralWorkflowRef<TInput, TOutput>
    EphemeralWorkflowDefinition<TInput, TOutput>.Reference { get; }
DurableWorkflowRef<TInput> DurableWorkflowDefinition<TInput>.Reference { get; }
DurableWorkflowRef<TInput, TOutput>
    DurableWorkflowDefinition<TInput, TOutput>.Reference { get; }
```

The init builder exposes only `Init`. The completion builder exposes only `Build` and
`TryBuild`. `Build` throws one `WorkflowDefinitionException` containing the same accumulated
diagnostics returned by `TryBuild`. A workflow output and its optional fixed outcome metadata
commit atomically with `End`. There is no dynamic outcome-name selector in v1; dynamic
business classification belongs in `TOutput`. Only the parameterless/selector-only overloads mean
unnamed completion; an explicit null output selector or outcome throws `ArgumentNullException` at
the fluent call.

Every `(DefinitionId, DefinitionVersion)` is immutable and fingerprint-bound. Registration or
rehydration with the same identity/version and a different compiled fingerprint fails with a
typed conflict. The fingerprint covers only inspectable authored structure: node/member kinds,
ordering, strong values, referenced step/workflow types, static request values, and codec format.
It does not pretend to hash delegate IL, DI configuration, or external adapter behavior.
Changing a selector/projector/merge/output delegate body, step construction/configuration, DAG
mapping logic, or external-request construction therefore requires a new
`DefinitionVersion`; the version bump is the sole v1 contract for opaque code changes.

`Validation<T>` is valid only when it has a value and no error diagnostic; warnings may accompany
a value. Invalid results have no value. `Build` throws `WorkflowDefinitionException` containing the
same immutable diagnostic sequence returned by `TryBuild`; it does not wrap just the first error.
Diagnostics are ordered by `AuthoredLocation.Value`, then ordinal `Code`; related locations are
ordered the same way. Codes/severity/locations are contract data, while message wording may improve.

### 17.2.3 Steps, policies, waits, and structural control

```csharp
TBuilder Then<TStep>() where TStep : IStep<TState>;

TSelectedEphemeralBuilder Then(
    Func<StepContext<TState>, ValueTask> body);

TSelectedEphemeralBuilder Then(
    Func<StepContext<TState>, CancellationToken, ValueTask> body);

TBuilder WithRetry(int maxAttempts, TimeSpan? fixedDelay = null);
TBuilder WithStepTimeout(TimeSpan timeout);

TRootBuilder CompleteWithin(TimeSpan timeout);

TBuilder If(
    Func<ReadOnlyStateSnapshot<TState>, bool> condition,
    Action<TSelectedNestedBuilder> then,
    Action<TSelectedNestedBuilder>? otherwise = null);

TRootBuilder While(
    Func<ReadOnlyStateSnapshot<TState>, bool> condition,
    Action<TSelectedNestedBuilder> body);

TBuilder Wait(
    WorkflowEventContract eventContract,
    Func<ReadOnlyStateSnapshot<TState>, CorrelationId> correlation);

TBuilder Wait(
    WorkflowEventContract eventContract,
    Func<ReadOnlyStateSnapshot<TState>, CorrelationId> correlation,
    TimeSpan timeout);

TBuilder Wait<TPayload>(
    WorkflowEventContract<TPayload> eventContract,
    Func<ReadOnlyStateSnapshot<TState>, CorrelationId> correlation);

TBuilder Wait<TPayload>(
    WorkflowEventContract<TPayload> eventContract,
    Func<ReadOnlyStateSnapshot<TState>, CorrelationId> correlation,
    TimeSpan timeout);

TSelectedDurableBuilder Publish(
    WorkflowEventContract eventContract,
    Func<ReadOnlyStateSnapshot<TState>, CorrelationId> correlation);

TSelectedDurableBuilder Publish<TPayload>(
    WorkflowEventContract<TPayload> eventContract,
    Func<ReadOnlyStateSnapshot<TState>, CorrelationId> correlation,
    Func<ReadOnlyStateSnapshot<TState>, TPayload> payload);

TBuilder Delay(TimeSpan duration);

DurableWorkflowCompletionBuilder<TInput> ContinueAsNew(
    Func<ReadOnlyStateSnapshot<TState>, TState> replacementState);

TSelectedEphemeralBuilder WithTransientPool(TransientPoolName pool);

public abstract record StepResult
{
    private protected StepResult();
    public sealed record Completed : StepResult;
    public sealed record Failed(OrcaCoreException Error) : StepResult;
    public sealed record WaitForEvent(
        WorkflowEventContract EventContract,
        CorrelationId CorrelationId) : StepResult;
    public sealed record WaitForEvent<TPayload>(
        WorkflowEventContract<TPayload> EventContract,
        CorrelationId CorrelationId) : StepResult;
}

public sealed class WorkflowWaitTimeoutException : OrcaCoreException
{
    internal WorkflowWaitTimeoutException(
        WorkflowEventContract eventContract,
        CorrelationId correlationId);
    internal WorkflowWaitTimeoutException(
        EventName subscriptionName,
        CorrelationId? correlationId);
    public WorkflowEventContract? EventContract { get; }
    public CorrelationId? CorrelationId { get; }
    public EventName? SubscriptionName { get; }
}

public sealed class StepAttemptTimeoutException : OrcaCoreException
{
    internal StepAttemptTimeoutException(
        StepOperationId operationId,
        int attemptNumber,
        TimeSpan timeout);
    public StepOperationId OperationId { get; }
    public int AttemptNumber { get; }
    public TimeSpan Timeout { get; }
}

public sealed class WorkflowDeadlineExceededException : OrcaCoreException
{
    internal WorkflowDeadlineExceededException(DateTimeOffset deadline);
    public DateTimeOffset Deadline { get; }
}

public sealed class AmbiguousWaitRegistrationException : OrcaCoreException
{
    internal AmbiguousWaitRegistrationException(
        DefinitionId definitionId,
        WorkflowEventContract eventContract,
        CorrelationId correlationId);
    public DefinitionId DefinitionId { get; }
    public WorkflowEventContract EventContract { get; }
    public CorrelationId CorrelationId { get; }
}

public sealed class WorkflowStateTypeMismatchException : OrcaCoreException
{
    internal WorkflowStateTypeMismatchException(
        Type requestedType,
        Type registeredType);
    public Type RequestedType { get; }
    public Type RegisteredType { get; }
}

public sealed class WorkflowStateUnavailableException : OrcaCoreException
{
    internal WorkflowStateUnavailableException(InstanceId instanceId);
    public InstanceId InstanceId { get; }
}
```

`TBuilder` denotes the selected-mode builder on which a non-fan-out member appears;
`TRootBuilder` is the selected root builder and is the only receiver for `Parallel` or `ForEach`;
and `TSelectedEphemeralBuilder` is the applicable ephemeral root or nested builder.
`TSelectedNestedBuilder` retains mode and any enclosing lease restriction. The concrete families
are `EphemeralWorkflowBuilder<TInput,TState>`,
`DurableWorkflowBuilder<TInput,TState>`, `DurableNestedBuilder<TInput,TState>`, the selected
ephemeral/durable branch and item builders, and the dedicated `DurableLeaseWorkflowBuilder`,
`DurableLeaseNestedBuilder`, `DurableLeaseBranchBuilder`, and `DurableLeaseItemBuilder`
families. The exact
availability table is:

| Member | Root | Nested conditional/loop | Root-`Parallel` branch/root-`ForEach` item | Leased body |
|---|---:|---:|---:|---:|
| `Then<TStep>`, retry, step timeout, `Wait`, `Delay`, nested `If` | yes | yes | yes | yes |
| Ephemeral `ValueTask` lambda `Then` | ephemeral | ephemeral | ephemeral | n/a |
| Root `While` | yes | no | no | no |
| Root `Parallel` | yes | no | no | no |
| Root `ForEach` | yes | no | no | no |
| `Return` | no | no | branch/item only | leased branch/item only |
| `WithTransientPool` | ephemeral | ephemeral | ephemeral | n/a |
| `AcquireResources` | durable | durable when no lease is active | durable branch/item when no lease is active | no |
| `Publish` | durable | durable | durable | durable |
| `Init` | init builder only | no | no | no |
| `CompleteWithin`, `End` | root sequence only | no | no | no |
| terminal `ContinueAsNew` | durable root sequence only | no | no | no |

Ordinary nested conditional/loop builders and root-`Parallel` branch/root-`ForEach` item builders
retain sequencing and nested `If`, but expose no `Parallel`, `ForEach`, or `While`. Dedicated
leased builders additionally expose no `AcquireResources` or `ContinueAsNew`; therefore every
fan-out entry point is root-only and no fan-out can begin while a lexical lease is live.

Ephemeral lambda bodies always return `ValueTask`; synchronous work returns
`ValueTask.CompletedTask`. A lambda mutates/replaces state and cannot return `StepResult`.
Exact-type `StepExecutionThrottle` configuration targets named `Then<TStep>()` steps only and
does not infer a throttle identity for a lambda.

Retry/timeout/transient-pool decorators attach to the immediately preceding business step, are
order-independent, and may each appear at most once for that step. A duplicate or attachment at
any other location is rejected eagerly at the fluent call with `WorkflowDefinitionException`
containing the one `SFE-AUTH-DECORATOR-001` diagnostic; this is not a C# compile-time error.
`maxAttempts` includes the initial policy attempt.
`WithStepTimeout` establishes one absolute deadline before dispatch. Durable mode commits it with
the attempt coordinate; ephemeral mode retains it only for the in-memory run. Subject to CR-030,
expiry fences and discards the copy. Durable elections use provider time under exclusion.
A committed retry gets a new `AttemptNumber` and eligibility while retaining `StepOperationId`.
A fresh deadline begins only after backoff and capacity admission at dispatch. Uncertain
host-loss redispatch retains the existing number/deadline and does not consume retry budget. When timeout wins on
the final allowed attempt, the step fails with `StepAttemptTimeoutException`. Durable attempt
coordinates, deadlines, and late-result fencing survive host replacement.

V1 retry has no predicate plug-in: an author `StepResult.Failed`, an unhandled step exception
normalized to failure, or `StepAttemptTimeoutException` consumes an attempt and retries when the
configured attempt budget remains. Cancellation, workflow deadline, termination, definition
conflict, and runtime invariant violations never retry. `fixedDelay` is the same before every
retry. A failed attempt discards its state copy; `Completed` commits it, and dynamic
`WaitForEvent` atomically commits it together with the validated wait registration before parking.

`CompleteWithin` begins at instance start and includes admission waits, retries, delays, event
waits, lease queueing, and every continue-as-new generation. Continue-as-new inherits the original
absolute deadline; it never resets the budget. When the deadline wins, the instance commits
terminal `TimedOut` with `WorkflowDeadlineExceededException`, prevents further admission, cancels
outstanding wait/timer obligations, signals active attempt tokens, suppresses branch/item merges,
and performs definite cleanup or resource quarantine. It does not wait for token-ignoring bodies
or claim that external protected work stopped.

`ContinueAsNew` is the unconditional terminal of a perpetual durable generation. It returns the
resultless durable completion builder, from which only `Build`/`TryBuild` remain available; no
`End`, step, decorator, or structural node can follow. Conditional/finite rollover is deferred.
At runtime the root must be the sole nonterminal fiber with no descendant scope or owned
obligation; a valid rollover installs replacement state atomically, increments generation, and
inherits the original absolute workflow deadline.

`maxAttempts`, workflow/step/wait timeouts, and `Delay` must be positive and finite; retry
`fixedDelay` may be zero but not negative. A zero `Delay` is rejected rather than becoming a
back-door author `Yield`. `CompleteWithin` may be authored at most once on the root builder. A
second call eagerly throws one `WorkflowDefinitionException` containing
`SFE-AUTH-DEADLINE-001`; the first deadline remains selected and is the related authored location.
The runtime serializes one winner among an event match, a wait timeout, and the workflow deadline.
If a structural wait's event loses to its wait timeout, the current root/branch/item fails with
`WorkflowWaitTimeoutException`. The engine cancels the event obligation before progression.
For an exclusive wait the exception carries its exact event contract and correlation, with
a null subscription name. For a shared wait it carries the subscription name and resolved
correlation filter, which is null for an unfiltered family. Its event contract is null because
no member won the occurrence. If the workflow deadline wins, neither the event nor wait timeout
may progress the now-terminal instance.
In a `WhenAllOutcomes` scope that failure is data for the parent merge; v1 does not add a separate
timeout callback builder.

The orchestration runtime owns timers, attempt fencing, persisted deadlines, and deterministic
time. Polly or another resilience library may be used inside application/provider code, but it
does not define workflow retry, timeout, replay, or terminal semantics.

Every step receives a runtime-owned `CancellationToken`. Workflow/branch/item cancellation and
deadline transitions signal it and fence any late result; authors do not opt individual steps in
or out through a fluent cancellation decorator.

### 17.2.4 Root-only `Parallel` and bounded root `ForEach`

```csharp
public sealed record BranchResult<TResult>(
    AuthoredBranchId BranchId,
    TResult Result);

public sealed class WorkflowFailure
{
    internal WorkflowFailure(
        string code,
        string message,
        AuthoredLocation authoredLocation,
        FailureOccurrence occurrence,
        IReadOnlyList<WorkflowFailure> causes);
    public string Code { get; }
    public string Message { get; }
    public AuthoredLocation AuthoredLocation { get; }
    public FailureOccurrence Occurrence { get; }
    public string? ExceptionType { get; }
    public IReadOnlyList<WorkflowFailure> Causes { get; }
}

public abstract record BranchOutcome<TResult>
{
    private protected BranchOutcome(AuthoredBranchId branchId);
    public AuthoredBranchId BranchId { get; }

    public sealed record Succeeded : BranchOutcome<TResult>
    {
        internal Succeeded(AuthoredBranchId branchId, TResult result);
        public TResult Result { get; }
    }

    public sealed record Failed : BranchOutcome<TResult>
    {
        internal Failed(AuthoredBranchId branchId, WorkflowFailure failure);
        public WorkflowFailure Failure { get; }
    }
}

public sealed record ForEachItemInput<TItem>(int Index, TItem Item);

public sealed record ForEachItemResult<TResult>(int Index, TResult Result);

public abstract record ForEachItemOutcome<TResult>
{
    private protected ForEachItemOutcome(int index);
    public int Index { get; }

    public sealed record Succeeded : ForEachItemOutcome<TResult>
    {
        internal Succeeded(int index, TResult result);
        public TResult Result { get; }
    }

    public sealed record Failed : ForEachItemOutcome<TResult>
    {
        internal Failed(int index, WorkflowFailure failure);
        public WorkflowFailure Failure { get; }
    }
}

ParallelJoinBuilder<TRootBuilder, TRootState, TResult>
    TRootBuilder.Parallel<TResult>(
        Action<TBranchScopeBuilder> branches);

TRootBuilder ParallelJoinBuilder<TRootBuilder, TRootState, TResult>.WhenAll(
    Func<ReadOnlyStateSnapshot<TRootState>,
         IReadOnlyList<BranchResult<TResult>>,
         TRootState> merge);

TRootBuilder ParallelJoinBuilder<TRootBuilder, TRootState, TResult>.WhenAllOutcomes(
    Func<ReadOnlyStateSnapshot<TRootState>,
         IReadOnlyList<BranchOutcome<TResult>>,
         TRootState> merge);

TBranchScopeBuilder Branch<TBranchState>(
    AuthoredBranchId branchId,
    Func<ReadOnlyStateSnapshot<TRootState>, TBranchState> input,
    Action<TSelectedBranchBuilder<TBranchState, TResult>> body);

TSelectedBranchBuilder<TBranchState, TResult> Return(
    Func<ReadOnlyStateSnapshot<TBranchState>, TResult> result);

TSelectedItemBuilder<TItemState, TResult> Return(
    Func<ReadOnlyStateSnapshot<TItemState>, TResult> result);

public sealed class ForEachOptions
{
    private ForEachOptions(int maxItems, int? maxConcurrency);
    public int MaxItems { get; }
    public int? MaxConcurrency { get; }
    public static ForEachOptions Create(int maxItems, int? maxConcurrency = null);
}

ForEachJoinBuilder<TRootBuilder, TRootState, TResult>
    TRootBuilder.ForEach<TItem, TItemState, TResult>(
        Func<ReadOnlyStateSnapshot<TRootState>, IReadOnlyList<TItem>> items,
        ForEachOptions options,
        Func<ForEachItemInput<TItem>, TItemState> input,
        Action<TSelectedItemBuilder<TItemState, TResult>> body);

TRootBuilder ForEachJoinBuilder<TRootBuilder, TRootState, TResult>.WhenAll(
    Func<ReadOnlyStateSnapshot<TRootState>,
         IReadOnlyList<ForEachItemResult<TResult>>,
         TRootState> merge);

TRootBuilder ForEachJoinBuilder<TRootBuilder, TRootState, TResult>.WhenAllOutcomes(
    Func<ReadOnlyStateSnapshot<TRootState>,
         IReadOnlyList<ForEachItemOutcome<TResult>>,
         TRootState> merge);
```

The compact `TRootBuilder` notation above is deliberately root-only. The companion contract
contains exactly one ephemeral and one durable `Parallel` scope/join family plus one ephemeral
and one durable `ForEach` join family; it does not imply non-root fan-out types. Root fan-out
branch/item bodies may sequence steps and use nested `If`; durable branch/item bodies may also
open a scoped resource lease when no ancestor lease is live.

The `Parallel` branch action must author at least one branch. A zero-branch scope never invokes a
merge with an empty list; `TryBuild` returns `SFE-AUTH-BRANCH-004` and `Build` throws a
`WorkflowDefinitionException` containing that diagnostic at the `Parallel` location. Empty
`ForEach` remains the separately approved valid empty-merge case.

Branch and item state is copied from a read-only parent snapshot and remains private. The
single merge returns the complete replacement parent state. In durable mode its pure delegate may
be re-invoked after a crash before commit, but exactly one normalized replacement state is
committed and replay never invokes it after that commit. Results/outcomes are ordered by authored
branch ordinal or item index, never by completion order.

`WorkflowFailure` is the detached, persistable, runtime-created failure projection exposed to a
merge; it never contains a live exception object or runtime stack. Its constructor and every
branch/item outcome constructor are internal, and the abstract outcome bases cannot be derived
outside OrcaCore. OrcaCore deterministically maps an `OrcaCoreException`, including one supplied
through `StepResult.Failed`, to its stable non-empty `Code`; a non-OrcaCore unhandled exception
normalizes to `WF-STEP-UNHANDLED`. Raw CLR type names and exception text are diagnostic message
material, not protocol identity. The mapping occurs before committing the terminal branch/item
outcome.

`WhenAll` waits for every branch/item to become terminal. If any terminal outcome is not
success, it does not invoke the merge and the scope fails after all have finished. One failure
produces that `WorkflowFailure`; multiple failures produce code `SFE-JOIN-FAILED` whose `Causes`
contain the original failures in authored branch/item-index order, never completion order.
`WhenAllOutcomes` also waits for all, commits one merge result from typed success and failure
outcomes, and completes the scope successfully. Its pure delegate may be retried
before that commit. Authors store the
summary in parent state and use a following `If` to accept it or fail through a named step that
returns `StepResult.Failed`; an ephemeral lambda may instead throw an `OrcaCoreException` from its
`ValueTask`. A structural `If` does not itself expose an `End` or failure terminal and cannot catch
an already terminal failed branch. Neither join automatically cancels a sibling.

Instance cancellation, operator termination, or `CompleteWithin` winning its commit race is an
ancestor terminal transition: it signals/fences every active branch/item and suppresses both
author merges. A merge cannot turn that terminal transition into success, so v1 branch/item
outcome types deliberately have no `Cancelled` variant. A scope-local wait or step timeout is a
`Failed` outcome and remains available to `WhenAllOutcomes`. This makes the workflow deadline a
real upper bound even when a branch is parked indefinitely.

`ForEachOptions.Create` requires positive `MaxItems` and, when present, positive
`MaxConcurrency`. Both modes synchronously validate `IReadOnlyList.Count`, copy, codec-round-trip,
and detach one finite logical item snapshot before admitting any item, so later mutation of a caller-owned list
cannot affect execution. Durable mode may re-invoke the pure selector before a winning commit,
but commits exactly one snapshot and replay reuses it.
Stable item identity includes the scope occurrence and item index. The effective item
concurrency is the lower of the optional node cap and host
`MaxConcurrentExecutionPathsPerInstance`. Exceeding the authored item bound or failing codec
round-trip validation fails deterministically before partial admission.
An oversized `Count` fails before per-item copying or admission.
An empty snapshot is valid: no item is admitted and the selected merge is invoked once with an
empty ordered list. `MaxItems` is an upper bound, not a non-empty assertion.
The item-state projector receives only `ForEachItemInput<TItem>`: the detached item plus its
zero-based index. Shared parent/run data needed by item work is placed explicitly in `TItem` by
the finite-list selector; the projector has no hidden parent-state parameter.

### 17.2.5 Scoped durable resource leasing

```csharp
public sealed class ResourceLeaseRequirement
{
    private ResourceLeaseRequirement(ResourcePoolName pool, int units);
    public ResourcePoolName Pool { get; }
    public int Units { get; }

    public static ResourceLeaseRequirement Require(
        ResourcePoolName pool,
        int units = 1);
}

public sealed class ResourceLeaseRequest
{
    private ResourceLeaseRequest(IReadOnlyList<ResourceLeaseRequirement> requirements);
    public IReadOnlyList<ResourceLeaseRequirement> Requirements { get; }

    public static ResourceLeaseRequest Create(
        ResourceLeaseRequirement first,
        params ResourceLeaseRequirement[] additional);
}

DurableWorkflowBuilder<TInput, TState> AcquireResources(
    ResourceLeaseRequest request,
    Action<DurableLeaseWorkflowBuilder<TInput, TState>> body);

DurableWorkflowBuilder<TInput, TState> AcquireResources(
    Func<ReadOnlyStateSnapshot<TState>, ResourceLeaseRequest> request,
    Action<DurableLeaseWorkflowBuilder<TInput, TState>> body);

DurableNestedBuilder<TInput, TState> AcquireResources(
    ResourceLeaseRequest request,
    Action<DurableLeaseNestedBuilder<TInput, TState>> body);

DurableNestedBuilder<TInput, TState> AcquireResources(
    Func<ReadOnlyStateSnapshot<TState>, ResourceLeaseRequest> request,
    Action<DurableLeaseNestedBuilder<TInput, TState>> body);

DurableBranchBuilder<TBranchState, TResult> AcquireResources(
    ResourceLeaseRequest request,
    Action<DurableLeaseBranchBuilder<TBranchState, TResult>> body);

DurableBranchBuilder<TBranchState, TResult> AcquireResources(
    Func<ReadOnlyStateSnapshot<TBranchState>, ResourceLeaseRequest> request,
    Action<DurableLeaseBranchBuilder<TBranchState, TResult>> body);

DurableItemBuilder<TItemState, TResult> AcquireResources(
    ResourceLeaseRequest request,
    Action<DurableLeaseItemBuilder<TItemState, TResult>> body);

DurableItemBuilder<TItemState, TResult> AcquireResources(
    Func<ReadOnlyStateSnapshot<TItemState>, ResourceLeaseRequest> request,
    Action<DurableLeaseItemBuilder<TItemState, TResult>> body);

public sealed class ResourceLeaseExecutionContext
{
    internal ResourceLeaseExecutionContext(LeaseProtectionToken protectionToken);
    public LeaseProtectionToken ProtectionToken { get; }
}

public sealed class LeaseLostException : OrcaCoreException
{
    internal LeaseLostException(
        LeaseProtectionToken protectionToken,
        IReadOnlyList<ResourcePoolName> missingPools);
    public LeaseProtectionToken ProtectionToken { get; }
    public IReadOnlyList<ResourcePoolName> MissingPools { get; }
}

public sealed class ResourcePoolNotConfiguredException : OrcaCoreException
{
    internal ResourcePoolNotConfiguredException(
        IReadOnlyList<ResourcePoolName> missingPools);
    public IReadOnlyList<ResourcePoolName> MissingPools { get; }
}

public enum ProtectedWorkStopConfirmationStatus
{
    Released,
    AlreadyConfirmed,
    NotConfirmable,
    TokenNotFound,
    ConfirmationConflict
}

public interface IDurableResourceLeaseRecovery
{
    ValueTask<ProtectedWorkStopConfirmationStatus> ConfirmProtectedWorkStoppedAsync(
        LeaseProtectionToken protectionToken,
        StopConfirmationId confirmationId,
        CancellationToken cancellationToken = default);
}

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

public interface IDurableResourceLeaseDiagnostics
{
    IAsyncEnumerable<DurableResourceLeaseObligationSnapshot>
        EnumerateOutstandingAsync(CancellationToken cancellationToken = default);

    ValueTask<DurableResourceLeaseObligationSnapshot?> GetAsync(
        LeaseProtectionToken protectionToken,
        CancellationToken cancellationToken = default);
}
```

There is no empty-call-capable `params` acquisition overload, point acquisition, fiber-lifetime
acquisition, author duration, expiry backstop, holder ID, renewal token, or mutable request.
`Require` rejects a null/default pool and non-positive units. `Create` requires its non-null
first item, copies the additional array, and rejects null items or duplicate pool names.
A selector is deterministic and side-effect-free; durable execution normalizes and commits its
non-empty request before any provider mutation and reuses it for that scope occurrence.
Statically authored requests are checked against the selected durable host during definition
registration. A selector-produced request is checked after normalization; any well-formed but
unconfigured names fail the requesting root/branch/item with non-retryable
`ResourcePoolNotConfiguredException`
before queue or pool mutation. `MissingPools` is a non-empty immutable distinct list in ordinal
name order, so an unknown pool can never park indefinitely.

The root, root-nested, branch, and item overload pairs above are exhaustive. Branch/item
conditional bodies retain their enclosing `DurableBranchBuilder`/`DurableItemBuilder` family;
root conditional/loop bodies use `DurableNestedBuilder`. The four leased builder families expose
the ordinary step/`If`/wait/`Publish`/delay/return capabilities appropriate to their parent but omit every
fan-out member (`Parallel` and `ForEach`), `AcquireResources`, and `ContinueAsNew`.

The complete request is granted atomically. If unavailable, only the requesting fiber parks;
unrelated siblings may continue. The lease remains held while its lexical body is running or
parked in `Wait`, and releases before the parent builder resumes after normal body completion.
A `Wait` authored after the scope observes an already-released lease. Sequential scopes and
per-root-`While`-iteration scopes are legal because the earlier lexical scope has exited.
OrcaCore never silently releases and later reacquires at a wait: that could resume with different
capacity after external work has escaped the bracket. Authors place a long wait after the scope
when the wait is unrelated to proving the protected work stopped, then open a new scope only if
later steps need capacity again. When a terminal watcher report is the proof required to release
protected external work, the `Wait` and its immediate identity/terminality validation remain
inside the same lexical lease. The scope is no wider than that protected obligation.

Cancellation, failure, workflow deadline, and termination race with grant through the persisted
handoff protocol. If cancellation commits while the obligation is still `Queued` and before
governance reservation, the request transitions to `CancelledBeforeGrant`, creates no ticket,
reserves zero units, and cannot later be granted. If the atomic governance reservation commits
first, grant wins that boundary and cancellation cannot erase its exact tickets. Cancellation
before `WorkflowActivationCommitted` performs one exact compensating release because author code
was never admitted; cancellation after activation follows normal causally proven release or the
ambiguity-preserving quarantine path. Delayed or duplicate loser commands are idempotent stale
no-ops. No interleaving may create a partial grant, ghost ticket, or both a cancelled-before-grant
and granted outcome.
Independent siblings may acquire independently. A descendant cannot acquire while an ancestor
scope is queued, pending-commit, held, review-marked, or ambiguous-held, and concurrently needed
resources belong in one request. A root `Parallel` branch or root `ForEach` item may independently
open its own lease when no ancestor lease is live, but the resulting leased body cannot fan out or
reacquire. The compiler and runtime repeat the ancestry/quiescence and location checks for
hand-built or stale plans.

The obligation lifecycle is `Queued -> PendingCommit -> Held -> ReviewMarked -> AmbiguousHeld ->
Quarantined -> Released`. A transition may skip an inapplicable intermediate state, but never
reverses or allocates a successor ticket under the same obligation. A retryable leased-step
timeout, ambiguous submit, or recovered in-flight attempt moves `Held`/`ReviewMarked` to
`AmbiguousHeld`, preserves the same `StepOperationId`, protection token, ticket identities,
pool units, provider generations, fiber/scope occurrence, and reserved capacity, and retries under
that obligation. No overlapping retry starts while the prior in-process leased body still runs;
host-loss recovery requires CR-018 proof before retry. A successful retry does not
erase the recorded ambiguity.

Normal completion without ambiguity, definite pre-effect failure, and causally proven
never-started/cleaned-up work release exactly once before parent resume. If ambiguity remains when
the lexical scope tries to exit, retries exhaust, or cancellation, workflow deadline, forced
termination, or abandonment wins, one atomic commit transfers `AmbiguousHeld` to `Quarantined`
before branch/item failure, merge, parent continuation, or terminal progression. Quarantined units
remain reserved until a trusted idempotent confirmation proves every protected work item stopped,
became terminal, or was end-to-end fenced. A delete acknowledgement, elapsed time, workflow
terminal status, Kubernetes label, or successful retry alone is not proof. A stale/mismatched
confirmation cannot release another occurrence.

If workflow state says an occurrence is pending, held, ambiguous-held, or quarantined but the governance aggregate
has lost any matching ticket, the runtime never silently recreates or reacquires it. It commits
terminal `LeaseLostException`, fences progression and merges, emits a critical provider-integrity
signal, transitions the diagnostic obligation to `DurableResourceLeaseObligationStatus.LeaseLost`,
and requires operator/provider repair; external protected work is still treated as
possibly live. This is provider-corruption evidence, not capacity available for a successor.

For a branch/item used by `WhenAllOutcomes`, a definite failure may release normally and become
a merge-visible `Failed` outcome. If protected work is ambiguous, one commit first transfers the
lease ticket/token from the lexical scope into runtime-owned quarantine and records the branch or
item as failed; only then may the parent merge/progress. The merge cannot release, reuse, or
confirm that obligation, and normal workflow/scope completion never reclaims it. A later
acquisition is a new occurrence with a new token, is no longer an ancestry conflict with the
detached terminal scope, and queues against the capacity still reserved by quarantine. An
ancestor workflow deadline/operator termination still suppresses the merge under the join rule
above while retaining quarantine.

`LeaseProtectionToken` is runtime-created and round-trippable so an integration can label
protected work. It is minted and committed with the queued obligation before capacity admission,
is delivered to author code only after grant through `StepContext<TState>.ResourceLease`, remains stable across
that occurrence's step retries/replay/host replacement, and is never reused by another loop
iteration, item, branch, or continue-as-new generation. `StopConfirmationId` is caller-created
and idempotent. The recovery and diagnostics interfaces are advanced host-management trust
boundaries for a trusted in-process reconciler/operator, not workflow-authoring or provider-storage
SPIs, and contain no Kubernetes, AWS, or job-system type. `EnumerateOutstandingAsync` returns
detached snapshots for every queued/reserved/ambiguous/quarantined/provider-integrity obligation
and excludes ordinary released history. Exact `GetAsync` may return a retained confirmation
tombstone. The public advanced interface itself has no caller-identity or per-call authorization
parameter: the in-process host-management boundary is trusted. V1 exposes no remote diagnostics
endpoint; any host adapter that exposes one SHALL authorize the request and redact protection and
ownership facts before returning any snapshot, with no partial result on denial. Exact ticket,
pool, unit, provider-generation, owner occurrence, review, quarantine, and confirmation facts give
operators a discovery-to-confirmation path without exposing the raw governance event stream.

Stop confirmation is serialized with normal release and uses this exhaustive, ordered result
matrix. Confirmation-ID bindings are evaluated before token lifecycle: an ID bound to another
token always returns `ConfirmationConflict`; an ID already bound to this token always returns
`AlreadyConfirmed`. Only an unbound ID proceeds to the remaining lifecycle rows.

| Token/confirmation state | Result | Capacity effect |
|---|---|---|
| Confirmation ID is bound to another token, regardless of supplied-token lifecycle | `ConfirmationConflict` | none |
| Confirmation ID is bound to this token, regardless of supplied-token lifecycle | `AlreadyConfirmed` | none |
| Unbound ID; known token is still queued, pending-commit, held, review-marked, or ambiguous-held by a live lexical scope | `NotConfirmable` | none |
| Unbound ID; known token is quarantined | `Released` | bind ID and release exactly once |
| Unbound ID; token was already released by an accepted confirmation | `AlreadyConfirmed` | none |
| Unbound ID; token was normally released, never existed, or its retained record was purged | `TokenNotFound` | none |

If normal release wins the serialized race, confirmation observes `TokenNotFound`; if confirmation
wins, later lexical cleanup is an idempotent no-op. Accepted confirmation bindings and released
token tombstones are retained at least as long as the owning workflow record and provider dedup
window; after an explicit coordinated purge, a later call may return `TokenNotFound` but can never
release successor capacity. The interface lives in the advanced host-management namespace
`OrcaCore.Hosting.ResourceLeases`, separate from workflow authoring and provider storage ports.

### 17.2.6 Typed DAG planning

`OrcaCore.Dag` is a separate application-contract project/package. `OrcaCore.Dag.Hosting` is its
runtime adapter and depends on both `OrcaCore.Dag` and the isolated advanced durable-host bridge;
OrcaCore application/core projects never depend on either DAG package.

The independently approved post-gate `admit-dag-authoring-friend-boundary` contract names
`OrcaCore -> OrcaCore.Dag` solely to construct the five compiler-created application value
families used by `Build`/`TryBuild`: `Validation<T>`, `WorkflowDiagnostic`, `AuthoredLocation`,
`DefinitionFingerprint`, and `WorkflowDefinitionException`. It retains internal constructors,
the existing diagnostic catalog and ordering, and one shared canonical UTF-8/SHA-256 fingerprint
operation; compiled-metadata verification must limit DAG's actual internal type and member
references to the exact reviewed set. The friend is compiled in the independently approved
Task 8.2 checkpoint `a9f835f939d683500ca231c7ba491ab8eae2aaae`. It adds no `Core -> Dag`
dependency or child-start access.

<!-- runtime-view-contract:start -->
#### Independently source-approved DAG runtime-view boundary (Tasks 2.1–2.4)

The separate `admit-dag-hosting-runtime-view` contract independently approves a ninth friend,
`OrcaCore.Dag -> OrcaCore.Dag.Hosting`, at checkpoint `43d869fc29e7daa3ec567d4602960f458eb98492`,
with direct-child approval evidence `1ea7f44b5a32d058e04b913f387317c21747add5`. It is canonical
at independently approved checkpoint `a0da21ba9597e3864a3d4134120fbb0138417bd7`, with evidence `6c8bcd02bf6c747800c17dbc27afce53d24efbc1`. The ninth friend and exact view are independently source-approved and checkpointed at `4eb2e8d3a68e0ae7d873bd4f54c53735beefb132`, with direct-child evidence `2fdfa59a747a5d1d1667abd63a8def88168a172b`. Its exact
three-type/fifteen-member descriptor/evaluator contract is stated in full below. All three types
are in `OrcaCore.Dag`; the source-approved checkpoint implements the approved internal syntax, not new public surface.
It exposes no mapper delegates, mutable drafts, constructors or public compiled metadata.
The existing `OrcaCore -> OrcaCore.Dag` six-signature authoring grant remains unchanged.
The durable bridge, not Dag, decodes successful committed dependency outputs into detached
values of the declared output types before the evaluator receives them. Hosting submits the
typed mapped input and declared type back to that bridge for codec normalization, exact-byte
fingerprinting and once-only commit before child start. These contract statements grant no
durable-bridge implementation authority; that work remains in reshape Tasks 8.4/8.5.

```csharp
// On the existing public WorkflowDagPlan<TRunInput>:
internal DagRuntimeView<TRunInput> GetRuntimeView();

internal sealed class DagRuntimeView<TRunInput>
{
    internal IReadOnlyList<DagRuntimeNodeDescriptor> Nodes { get; }
    internal DagMappedInputResult EvaluateMapping(
        DagNodeRef node,
        TRunInput immutableRunInput,
        IReadOnlyDictionary<DagNodeRef, object?> successfulDirectDependencyOutputs);
}

internal sealed class DagRuntimeNodeDescriptor
{
    internal DagNodeRef Reference { get; }
    internal int AuthoredOrdinal { get; }
    internal DefinitionId ChildDefinitionId { get; }
    internal DefinitionVersion ChildDefinitionVersion { get; }
    internal DefinitionFingerprint ChildFingerprint { get; }
    internal Type InputType { get; }
    internal Type? OutputType { get; }
    internal IReadOnlyList<DagNodeRef> Dependencies { get; }
}

internal sealed class DagMappedInputResult
{
    internal bool IsValid { get; }
    internal object? Input { get; }
    internal Type? InputType { get; }
    internal string? FailureCode { get; }
}
```

The consumed members are exactly these fifteen decoded method/getter signatures:

1. `WorkflowDagPlan<TRunInput>.GetRuntimeView() : DagRuntimeView<TRunInput>`
2. `DagRuntimeView<TRunInput>.get_Nodes() : IReadOnlyList<DagRuntimeNodeDescriptor>`
3. `DagRuntimeView<TRunInput>.EvaluateMapping(DagNodeRef, TRunInput, IReadOnlyDictionary<DagNodeRef, object?>) : DagMappedInputResult`
4. `DagRuntimeNodeDescriptor.get_Reference() : DagNodeRef`
5. `DagRuntimeNodeDescriptor.get_AuthoredOrdinal() : int`
6. `DagRuntimeNodeDescriptor.get_ChildDefinitionId() : DefinitionId`
7. `DagRuntimeNodeDescriptor.get_ChildDefinitionVersion() : DefinitionVersion`
8. `DagRuntimeNodeDescriptor.get_ChildFingerprint() : DefinitionFingerprint`
9. `DagRuntimeNodeDescriptor.get_InputType() : Type`
10. `DagRuntimeNodeDescriptor.get_OutputType() : Type?`
11. `DagRuntimeNodeDescriptor.get_Dependencies() : IReadOnlyList<DagNodeRef>`
12. `DagMappedInputResult.get_IsValid() : bool`
13. `DagMappedInputResult.get_Input() : object?`
14. `DagMappedInputResult.get_InputType() : Type?`
15. `DagMappedInputResult.get_FailureCode() : string?`

Constructors, setters, extra overloads, delegates, drafts and all other non-public members
or types remain forbidden. Nodes and dependencies are defensive immutable snapshots. Success
returns IsValid true, typed Input (possibly null), exact declared InputType and null FailureCode.
Failure returns IsValid false, null Input/InputType and DAG_INPUT_MAPPING_INVALID.

Approved and source-implemented successful-null evaluator contract: presence of a successful
committed output and its value are distinct. `OutputOf<T>` returns a present null when the
declared output is a reference type or `Nullable<T>`; C# nullable-reference annotations are
not a runtime discriminator. Missing, foreign, undeclared, non-direct, wrong-type and
nonnullable-value null accesses still fail as `DAG_INPUT_MAPPING_INVALID`. Successful mapped
null input follows the same declared-type rule and remains distinguishable from failure.
The bridge still certifies and normalizes the fixed-codec shape; no decoder moves into Dag.
The runtime-view evaluator implements and tests this behavior at independently approved
source checkpoint `4eb2e8d3a68e0ae7d873bd4f54c53735beefb132`. Durable bridge
decode/normalization/commit remains a separate unimplemented reviewed target.

Mapper exceptions derived from `Exception`, including mapper-thrown `OperationCanceledException`, SHALL become `DAG_INPUT_MAPPING_INVALID`, except `OutOfMemoryException`, `StackOverflowException`, and `AccessViolationException`, which SHALL NOT be converted. Host/run cancellation observed outside mapper evaluation SHALL retain the runtime cancellation outcome. Before invoking the evaluator, an ordinary declared-type output decode/materialization failure SHALL fail the node as `DAG_INPUT_MAPPING_INVALID`, without invoking its mapper, committing input, or starting a child; protocol-integrity or storage failures SHALL remain runtime failures and SHALL NOT be disguised as mapper failures.
<!-- runtime-view-contract:end -->

<!-- dag-public-handle-seam:current -->
The independently implementation-reviewed Task 8.6 facade extends this same friend by exactly the two
internal public-handle constructors listed in §17.2.6. The compiled boundary remains three
non-public types and becomes seventeen members: the fifteen runtime-view members plus those
constructors. Dag owns typed throws and node/output type checks; Dag.Hosting wires handles,
closed public results, snapshots and enum projections; the durable side owns codec/binding
decisions and opaque conflict, failure and fingerprint creation. No friend or package edge is
added. Implementation and canonical synchronization are approved at `b9dcdef7` / `598c6d4`;
the main merge and remediations are approved at `1e960fc4` / `94e9aca5`. Owner-authorized Task 3.2
records Complete activation after the remaining review findings are verified. Earlier approvals
retain their original scope; no independent contract verdict is inferred.
<!-- dag-public-handle-seam:current:end -->


```csharp
public static class Dag
{
    public static WorkflowDagBuilder<TRunInput> Define<TRunInput>(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion);
}

public sealed class WorkflowDagBuilder<TRunInput>
{
    internal WorkflowDagBuilder();

    public DagNodeBuilder<TRunInput, TNodeInput> Node<TNodeInput>(
        DagNodeId nodeId,
        DurableWorkflowRef<TNodeInput> workflow);

    public DagNodeBuilder<TRunInput, TNodeInput, TNodeOutput>
        Node<TNodeInput, TNodeOutput>(
        DagNodeId nodeId,
        DurableWorkflowRef<TNodeInput, TNodeOutput> workflow);

    public WorkflowDagPlan<TRunInput> Build();
    public Validation<WorkflowDagPlan<TRunInput>> TryBuild();
}

public sealed class DagNodeBuilder<TRunInput, TNodeInput>
{
    internal DagNodeBuilder();
    public DagNodeBuilder<TRunInput, TNodeInput> DependsOn(
        params DagNodeRef[] dependencies);

    public DagNodeRef MapInput(
        Func<DagNodeInputContext<TRunInput>, TNodeInput> input);
}

public sealed class DagNodeBuilder<TRunInput, TNodeInput, TNodeOutput>
{
    internal DagNodeBuilder();
    public DagNodeBuilder<TRunInput, TNodeInput, TNodeOutput> DependsOn(
        params DagNodeRef[] dependencies);

    public DagNodeRef<TNodeOutput> MapInput(
        Func<DagNodeInputContext<TRunInput>, TNodeInput> input);
}

public class DagNodeRef
{
    internal DagNodeRef(DagNodeId nodeId);
    public DagNodeId NodeId { get; }
}

public sealed class DagNodeRef<TOutput> : DagNodeRef
{
    internal DagNodeRef(DagNodeId nodeId);
}

public sealed class DagNodeInputContext<TRunInput>
{
    internal DagNodeInputContext();
    public TRunInput RunInput { get; }
    public TDependencyOutput OutputOf<TDependencyOutput>(
        DagNodeRef<TDependencyOutput> dependency);
}

public sealed class WorkflowDagPlan<TRunInput>
{
    internal WorkflowDagPlan();
    public DefinitionId DefinitionId { get; }
    public DefinitionVersion DefinitionVersion { get; }
    public DefinitionFingerprint DefinitionFingerprint { get; }
    public IReadOnlyList<DagNodeRef> Nodes { get; }
}

public sealed class DagRunId : IEquatable<DagRunId>
{
    private DagRunId(Guid value);
    public Guid Value { get; }
    public static DagRunId Parse(string value);
    public static bool TryParse(string? value, out DagRunId? runId);
}

public sealed class DagRunNotFoundException : OrcaCoreException
{
    internal DagRunNotFoundException(DagRunId runId);
    public DagRunId RunId { get; }
}

public sealed class DagRunDefinitionMismatchException : OrcaCoreException
{
    internal DagRunDefinitionMismatchException(
        DagRunId runId,
        DefinitionId expectedDefinitionId,
        DefinitionId actualDefinitionId,
        DefinitionVersion expectedDefinitionVersion,
        DefinitionVersion actualDefinitionVersion,
        DefinitionFingerprint expectedDefinitionFingerprint,
        DefinitionFingerprint actualDefinitionFingerprint);
    public DefinitionVersion ExpectedDefinitionVersion { get; }
    public DefinitionVersion ActualDefinitionVersion { get; }
    public DefinitionFingerprint ExpectedDefinitionFingerprint { get; }
    public DefinitionFingerprint ActualDefinitionFingerprint { get; }
    public DagRunId RunId { get; }
    public DefinitionId ExpectedDefinitionId { get; }
    public DefinitionId ActualDefinitionId { get; }
}

public sealed class DagObserverCapacityException : OrcaCoreException
{
    internal DagObserverCapacityException(DagRunId runId, int limit);
    public DagRunId RunId { get; }
    public int Limit { get; }
}

public sealed class DagRunFaultedException : OrcaCoreException
{
    internal DagRunFaultedException(DagRunId runId);
    public DagRunId RunId { get; }
}

public sealed class DagRunInputContractMismatchException : OrcaCoreException
{
    internal DagRunInputContractMismatchException(
        DefinitionId definitionId, DefinitionVersion definitionVersion,
        DefinitionFingerprint definitionFingerprint, Type attemptedRunInputType,
        Type? existingRunInputType, DagRunId? runId);
    public DefinitionId DefinitionId { get; }
    public DefinitionVersion DefinitionVersion { get; }
    public DefinitionFingerprint DefinitionFingerprint { get; }
    public Type AttemptedRunInputType { get; }
    public Type? ExistingRunInputType { get; }
    public DagRunId? RunId { get; }
}

public sealed class DagDefinitionRegistrationConflictException : OrcaCoreException
{
    internal DagDefinitionRegistrationConflictException(
        DefinitionRegistrationConflict conflict);
    public DefinitionRegistrationConflict Conflict { get; }
}

public sealed class DagStartIdempotencyConflictException : OrcaCoreException
{
    internal DagStartIdempotencyConflictException(
        StartIdempotencyConflict conflict);
    public StartIdempotencyConflict Conflict { get; }
}

public enum DagRunStatus
{
    Running,
    CancellationRequested,
    Succeeded,
    Failed,
    Cancelled
}

public enum DagNodeStatus
{
    Pending,
    Ready,
    Running,
    CancellationRequested,
    Succeeded,
    Failed,
    Cancelled,
    DependencyBlocked
}

public sealed record DagNodeSnapshot(
    DagNodeId NodeId,
    int AuthoredOrdinal,
    DagNodeStatus Status,
    IReadOnlyList<DagNodeId> Dependencies,
    InstanceId? ChildInstanceId,
    PayloadFingerprint? MappedInputFingerprint,
    bool OutputAvailable,
    DateTimeOffset? ReadyAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    WorkflowFailure? Failure);

public sealed record DagRunSnapshot(
    DagRunId RunId,
    DefinitionId DefinitionId,
    DefinitionVersion DefinitionVersion,
    DefinitionFingerprint DefinitionFingerprint,
    DagRunStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<DagNodeSnapshot> Nodes);

public abstract record DagNodeOutputResult<TOutput>
{
    private protected DagNodeOutputResult();
    public sealed record Available(TOutput Output) : DagNodeOutputResult<TOutput>;
    public sealed record Unavailable(
        DagNodeStatus Status,
        WorkflowFailure? Failure) : DagNodeOutputResult<TOutput>;
}

public abstract record DagRegistrationResult<TRunInput>
{
    private protected DagRegistrationResult();
    public DagDefinitionHandle<TRunInput> GetHandleOrThrow();
    public sealed record Registered(
        DagDefinitionHandle<TRunInput> Handle) : DagRegistrationResult<TRunInput>;
    public sealed record Conflict(
        DefinitionRegistrationConflict Error) : DagRegistrationResult<TRunInput>;
    public sealed record RunInputConflict(
        DefinitionId DefinitionId, DefinitionVersion DefinitionVersion,
        DefinitionFingerprint DefinitionFingerprint, Type ExistingRunInputType,
        Type AttemptedRunInputType) : DagRegistrationResult<TRunInput>;
}

public abstract record DagStartResult
{
    private protected DagStartResult();
    public DagRunHandle GetHandleOrThrow();
    public sealed record Accepted(
        DagRunHandle Handle,
        bool WasExisting) : DagStartResult;
    public sealed record Conflict(
        StartIdempotencyConflict Error) : DagStartResult;
    public sealed record RunInputConflict(
        DagRunId ExistingRunId, DefinitionId DefinitionId, DefinitionVersion DefinitionVersion,
        DefinitionFingerprint DefinitionFingerprint, Type AttemptedRunInputType) : DagStartResult;
}

public enum DagCancellationRequestStatus
{
    Requested,
    AlreadyRequested,
    AlreadyTerminal
}

public interface IDagDefinitionRegistry
{
    DagRegistrationResult<TRunInput> Register<TRunInput>(
        WorkflowDagPlan<TRunInput> plan);
}

public sealed class DagDefinitionHandle<TRunInput>
{
    internal DagDefinitionHandle(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        DefinitionFingerprint definitionFingerprint,
        Func<TRunInput, StartIdempotencyKey, CancellationToken, ValueTask<DagStartResult>> startOrGet,
        Func<DagRunId, CancellationToken, ValueTask<(
            DagRunHandle? Run,
            DefinitionId? ActualDefinitionId,
            DefinitionVersion? ActualDefinitionVersion,
            DefinitionFingerprint? ActualDefinitionFingerprint,
            bool RunInputContractDiffers)>> getRun);
    public DefinitionId DefinitionId { get; }
    public DefinitionVersion DefinitionVersion { get; }
    public DefinitionFingerprint DefinitionFingerprint { get; }

    public ValueTask<DagStartResult> StartOrGetAsync(
        TRunInput input,
        StartIdempotencyKey idempotencyKey,
        CancellationToken cancellationToken = default);

    public ValueTask<DagRunHandle> GetRunAsync(
        DagRunId runId,
        CancellationToken cancellationToken = default);
}

public sealed class DagRunHandle
{
    internal DagRunHandle(
        DagRunId runId,
        IReadOnlyList<DagNodeRef> planNodes,
        Func<CancellationToken, ValueTask<DagRunSnapshot>> getSnapshot,
        Func<DagNodeRef, CancellationToken,
            ValueTask<(DagNodeStatus Status, bool HasOutput, object? Output, WorkflowFailure? Failure)>> getOutput,
        Func<CancellationToken, ValueTask<DagRunSnapshot?>> waitForTerminal,
        Func<CancellationToken, ValueTask<DagCancellationRequestStatus?>> requestCancellation);
    public DagRunId RunId { get; }

    public ValueTask<DagRunSnapshot> GetSnapshotAsync(
        CancellationToken cancellationToken = default);

    public ValueTask<DagNodeOutputResult<TOutput>> GetOutputAsync<TOutput>(
        DagNodeRef<TOutput> node,
        CancellationToken cancellationToken = default);

    public ValueTask<DagRunSnapshot> WaitForTerminalAsync(
        CancellationToken cancellationToken = default);

    public ValueTask<DagCancellationRequestStatus> RequestCancellationAsync(
        CancellationToken cancellationToken = default);
}
```

The DAG run input is immutable for the run. `OutputOf` returns only the successful committed child
output of a declared direct resultful dependency. A resultless node can be a dependency but cannot
be passed to `OutputOf`. Because the projector is opaque code, the runtime validates every access
when it evaluates the mapping after all declared direct dependencies succeed. Access to an
undeclared, non-direct, resultless, foreign-plan, or otherwise unavailable dependency, or another
projector failure, fails that node with stable code `DAG_INPUT_MAPPING_INVALID` before mapped-input
commit or child start; its dependants become dependency-blocked and independent nodes remain
eligible. A valid projector may be re-invoked before commit, but exactly one codec-normalized node
input commits before child start and is reused after restart. `MappedInputFingerprint` hashes those
committed bytes; it does not claim to hash projector code. Child workflow state remains private.
Small immutable output DTOs flow through the DAG; large data, logs, artifacts, and datasets use
external references.

Each node calls `MapInput` exactly once; `Build` rejects inspectable faults: a missing/duplicate
mapping, duplicate node/dependency, self-dependency, cycle, or foreign-plan reference. It does not
claim to inspect delegate control flow for an `OutputOf` call. A structurally valid independent node
that maps only run input is legal and need not be consumed by another node. The builder copies
dependency arrays and preserves the first authored node ordinal. `Build` and `TryBuild` use the
same deterministic diagnostic set and ordering as workflow compilation.

Every node receives a zero-based authored ordinal. It is the stable snapshot order and the
admission/tie-break order among nodes that are simultaneously eligible. V1 has one fixed failure
rule rather than a public policy family: a failed node blocks all transitive dependants,
independent ready/running nodes continue, and the run becomes terminal only when no node can still
progress. Child `Failed`, `TimedOut`, or `Terminated` maps to node `Failed` with stable failure
codes `CHILD_FAILED`, `CHILD_TIMED_OUT`, or `CHILD_TERMINATED`; a child cancelled without a DAG-run
cancellation request maps to `Failed` with `CHILD_CANCELLED`. A run succeeds only when every node
succeeds. Snapshot/result values returned by the runtime and all nested collections are immutable
and detached; constructing an equivalent data value has no management authority. Every terminal
snapshot reports nodes in authored order.

Each node occurrence is one durable child workflow instance. Internal runtime child-start and
join commands provide idempotency, lineage, restart recovery, and cancellation propagation;
they are not public `RunChild`/`RunChildren` authoring members. Host option
`MaxConcurrentNodes` governs DAG-node admission separately from per-instance fiber limits and
durable resource pools. It counts every admitted nonterminal child instance, including one parked
in a wait, delay, or lease queue, until that child becomes terminal.

Host-configuration behavior outside the five facade-seam requirements: registration installs
the plan for recovery but does not certify that all referenced child workflows are configured in the durable engine. Before creating a run or
accepting replay, start requires every child binding (identity, version, fingerprint and value
contracts) to be installed on this host. A missing or incompatible child binding throws the
public `InvalidOperationException` before any run append or start-key binding. It is a host
configuration error, not stored-data corruption, and does not create a fourth result variant.

Registration installs the plan for recovery on this host. The definition binding has four parts:
identity, version, structural fingerprint and declared run-input contract. The durable side owns
the fixed-codec shape key; Dag and Dag.Hosting do not compute it. A different fingerprint returns
`Conflict(DefinitionRegistrationConflict)` first. An equal triple with another CLR `Type` or key
returns `RunInputConflict`; same-host idempotence requires both Type identity and equal key. A
conflict leaves the earlier registration intact. Unsupported declared codec types are rejected
before installation. Applications register their plans again at every host startup.

Before creating a run or accepting a replay, the durable side encodes the submitted run input,
decodes it with its declared type and requires byte-identical re-encoding. A value that fails
throws `NotSupportedException` before a run is committed or a start key is bound. The same shared representation check covers mapped node inputs, child outputs
and ordinary workflow values. A lossy mapped input fails its owning mapping before child admission. Byte equality protects representation, not meaning; changed semantics
require a definition-version bump.

`StartOrGetAsync` resolves the authoritative start-key owner, including after a competing create.
An equal triple, contract key and validated input bytes returns `Accepted` with that owner's
run id and `WasExisting = true`. An equal triple with another key returns the closed
`RunInputConflict` carrying the owner's run id. Every other difference, including equal keys
with different validated bytes, returns `Conflict(StartIdempotencyConflict)`. Storage failures,
integrity failures and caller cancellation still propagate. The separate internal explicit
run-id collision check is retained.

Before reopen or mapping, recorded input is checked against its own stored graph key, codec
format and fingerprint. Disagreement or malformed storage retains its integrity classification,
including when inspecting a start-key owner during replay. A valid graph key differing from the
installed plan, or well-formed bytes that fail decode-and-identical-re-encode with the installed
type, makes the run locally unavailable. The immutable-input verdict can be cached per run and
installed type. Recovery skips new mapping/admission without mutation, mapping failure or fault;
already committed child start, join and cancellation work still runs on any durable host.

`GetRunAsync` checks the definition triple before input compatibility. Absence throws
`DagRunNotFoundException`; another triple throws `DagRunDefinitionMismatchException` with expected
and actual identity, version and fingerprint; input incompatibility throws
`DagRunInputContractMismatchException` with the run id. Both closed `RunInputConflict` helpers
throw the latter exception. Its existing Type is present for registration and null for an
on-disk binding; its run id is null for registration and the owner's id for start.

Snapshots and outputs are detached. Nodes remain in authored order; a foreign-plan node is
rejected before querying. Output is available only for a successful resultful node, including a
valid null output. Pending, failed, cancelled and dependency-blocked nodes return `Unavailable`.
The public node projection maps `StartAuthorized` to `Running` and other states to their
same-named enum members. Run `StartedAt` is creation time.

`WaitForTerminalAsync` shares a local observation or subscribes and rechecks without polling. It returns a detached terminal
snapshot or throws `DagRunFaultedException` if the authoritative recheck observes `IntegrityFault`.
This is level-triggered: a fault reconciled before recheck is not reported and the wait continues.
A denied admission or renewal triggers one authoritative read for the shared observation. If the run
remains pending, public peers receive retryable `DagObserverCapacityException` carrying the run ID
and limit of 64. Caller cancellation affects only the local wait.

A structurally valid checkpoint in `IntegrityFault` is distinct from a corrupt stored run input.
All authoritative run reads validate the input against its own graph and its recorded
representation. Corruption throws `InvalidDataException` from reopen, replay, snapshots,
output reads, terminal waits and cancellation; notification/scheduler reads and internal poison
reconciliation fail closed as well. No mapper, cancellation, repair or fault record is committed
by those reads. Poison reconciliation is not input-data repair; corrupt stored input requires
restoration outside that operation before these APIs can proceed. A well-formed input that is
merely incompatible with an installed CLR type remains the separately specified binding mismatch.

A fault snapshot retains a nonterminal public status and null `CompletedAt`. Its status is
`CancellationRequested` when any checkpoint node is `CancellationRequested` or `Cancelled`,
otherwise `Running`. While faulted, cancellation returns `AlreadyRequested` for a previously
committed request; otherwise it throws `DagRunFaultedException` and commits nothing. The same
rule applies after process restart; no new public status member is introduced.

Node failures are durable-created values with `ExceptionType = null`, empty causes,
`FailureOccurrence.Root` and location `dag:$/dag-node:<eight-digit zero-based ordinal>`.
Only Failed and DependencyBlocked nodes carry a failure. Messages are fixed:

| Code | Message |
|---|---|
| `DAG_INPUT_MAPPING_INVALID` | The node input mapping was invalid. |
| `CHILD_FAILED` | The node child workflow failed. |
| `CHILD_TIMED_OUT` | The node child workflow timed out. |
| `CHILD_TERMINATED` | The node child workflow was terminated. |
| `CHILD_CANCELLED` | The node child workflow was cancelled without a run cancellation request. |
| `DEPENDENCY_BLOCKED` | A dependency of the node did not succeed. |

The ordinary success path therefore needs neither casts nor polling:

```csharp
var dagDefinition = dagRegistry.Register(plan).GetHandleOrThrow();
var start = await dagDefinition.StartOrGetAsync(input, idempotencyKey, token);
var run = start.GetHandleOrThrow();
var terminal = await run.WaitForTerminalAsync(token);
```

Cancellation is an idempotent request, not proof that a running child or external effect stopped.
One committed request prevents new admission, immediately marks pending/ready nodes `Cancelled`,
and marks running nodes `CancellationRequested` while propagating the request to their children.
Already dependency-blocked nodes remain `DependencyBlocked`. The run reaches `Cancelled` only
after every running child is terminal and no node can progress; child/protected-work cleanup keeps
its own quarantine semantics. Without a DAG-run cancellation request, any non-success child makes
the run `Failed`; otherwise all nodes succeeded and the run is `Succeeded`. No public DAG policy
selector, caller-owned ready/completed set, or child-management back door ships in v1.
Cancellation and final successful terminalization use one serialized winner: success first returns
`AlreadyTerminal`; cancellation first makes the eventual run `Cancelled` even if an already-running
child subsequently reports success.

### Durable DAG implementation status

[Run handles](../../src/OrcaCore.Dag/DagFacade.cs) support terminal waits and cancellation.
The [DAG coordinator](../../src/OrcaCore.Dag.Hosting/DagCoordinator.cs) limits mapping separately
from the per-run child limit.
See [qualification scope](12-acceptance-criteria.md#durable-dag-implementation-status).

<details>
<summary>Historical approval record — implementation status at the time of review</summary>

<!-- dag-run-contract-proposal:start -->
#### Approved durable DAG run contract; source pending (2026-10-05)

§17.2.6: the six child calls become subordinate to the fenced run coordinator; its closed input-commit result adds CapacityDeferred. Complete creation/caller-key binding, graph/input persistence, recovery/admission/failure closure, child joins, cancellation/poison and notifications are defined. Public application signatures and OutputOf/null/mapper policy stay unchanged; exact advanced API additions are catalogued, with no new friend or codec access in Dag/Hosting.

Full exact independently approved contract: [Task 1.1 RC-3](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-3-remediation-2026-10-05.md), with its exact API catalog. Earlier contract links below are rejected history. Approved RC-3 checkpoint e6802a3 / evidence 578593e; source pending. The four-block canonical transition is independently approved and checkpointed at 1770b2b, evidence 18bf865, activation 89e3b18. Source/provider slices remain independently reviewed and incomplete.

Rejected RC-1 predecessor (resolved lease parts retained by RC-3): Dag.Hosting owns admission/mapping coordination; Durable.Hosting owns bridge-only lease access and role-free committed child-join/cancel coordination. Provider FIFO grants one bounded mutation turn (5s lease, 15s absolute cap), then release before idle/child/capacity waits. New arrivals cannot starve prior joins/cancellation. Expired boot-host observer hints have bounded cleanup; compact changed-node events retain one current full checkpoint, not a full snapshot per event. The earlier linked contract is the rejected predecessor; the superseded rejected contract/API catalog was [RC-1 remediation](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-1-remediation-2026-10-04.md). No source, canonical sync or new friend is claimed.

Rejected RC-2 refinement (2026-10-05; superseded by RC-3 below): read/decode/evaluate/normalize immutable inputs outside all lease turns; retain one physical evaluation per node/host and completed receipts across unrelated version conflicts/capacity deferral. Short commit turns only recheck and append. No mapper time budget or expiry failure exists. Exact operational pressure/gauges, provider production/test clocks, same-host FIFO outcomes, explicit captured host-limit parameter, reachable DAG-role cancellation and StartAuthorized-only persisted state were in the rejected RC-2 successor. DG-P19–21 require real-storage evidence before source approval.
RC-3 approved contract (2026-10-05; source pending): MaxConcurrentNodes remains ONLY the PER-RUN child/start-intent ceiling, never a host-global mapper pool. The distinct internal DagEvaluationParallelismPerRun=1 uses dedicated isolated run lanes and fair round-robin dispatch; a stuck mapper retains its own lane, not another run's permit. Evaluate only the lowest Ready ordinal in the free child window, zero look-ahead, one evaluation OR receipt/run/host; successful admission rechecks authored order under the fence, never mapper-completion order. Cross-host evaluation duplicates are allowed one/run/boot host. A newly Ready lower node invalidates a higher speculative receipt to avoid single-host order deadlock; capacity/time/unrelated versions do not. Non-success joins transitively block descendants. Ready hints ack bounded local wake acceptance before mapping and continuous wrapping discovery recovers acked/lost/poisoned hints. DG-P22–24 require real-storage ordering, isolation and wake/death evidence later, not current acceptance credit. Docs 08 CP-025/027, doc 12 AC-609/611/617 and doc 17's distinct-limit taxonomy keep their existing obligations. No mapper exactly-once promise, new option or friend is introduced. The four reviewed blocks are canonical at 1770b2b; this first uncommitted source slice implements typed stream identity only, not run persistence, mapping, pumps or the durable bridge.

Transition addendum: [1.3/1.4 P3 dispositions](../../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-3-1-4-rc-3-transition-addendum-2026-10-05.md). Mapping may be evaluated once per run/boot host on competing hosts and after the named precommit invalidation; no exactly-once mapper invocation is promised.

<!-- dag-run-contract-proposal:end -->

</details>

#### Verified DAG projection recovery

DU-086 and PR-083 apply only to the existing typed DAG execution projection. The current public contracts, provider tiers, child workflow protocol, terminal observation rules, lease purposes and owner limits remain unchanged. Fenced advancement remains mandatory after reconstruction.

## 17.3 Shared compiler, fingerprint, and diagnostic contract

The shared compiler uses a positive allowlist for the selected mode and produces one immutable
plan with a format version and deterministic fingerprint. Compiled plans, instructions,
fibers, scopes, policies, and routing identities are implementation details. Compilation
validates the complete graph before registration, including:

- exactly one root `Init`, exactly one root generation terminal (`End` or unconditional durable
  `ContinueAsNew`), and complete successful-path termination;
- staged-builder and root/nested capability legality;
- deterministic unique branch/node identities and valid returns/merges;
- fixed-codec round-trip compatibility for state, input, branch/item results, workflow output,
  DAG inputs/outputs, and detached snapshots;
- positive authored `ForEachOptions` values and host-configured concurrency ceilings;
- no root loop cycle that can consume work forever without a business step, suspension,
  failure, continue-as-new, or exit; internal turn yielding is runtime-owned;
- one committed `StepOperationId` coordinate per logical step visit, distinct across loop,
  item, branch, and generation occurrences;
- scoped lease ancestry/quiescence, exact obligation identity, and selector/request validity;
- definition identity/version/fingerprint consistency.

Diagnostics have a stable machine-readable code, severity, and structured `AuthoredLocation`.
Message text may improve. A compile orders diagnostics by `AuthoredLocation.Value` and then `Code`,
both with ordinal string comparison. Local invalid arguments fail at the fluent call; eager
decorator misuse and duplicate `CompleteWithin` throw `WorkflowDefinitionException` with one
diagnostic; graph-wide diagnostics accumulate through `TryBuild` and `Build` throws the same
immutable ordered set.

Every authored delegate other than an ephemeral lambda business-step body is deterministic and
side-effect-free. Durable `Init`, conditions, selectors, input/output projectors, merges, and
`End` output selectors may be invoked more than once before their result wins a commit. OrcaCore
guarantees one committed normalized result and no delegate re-invocation after that commit, not
exactly-once delegate invocation. Durable business steps may repeat under DU-056 and use
`StepOperationId` for external idempotency.

The complete first-release workflow compiler/runtime diagnostic catalog is below. Every entry has
severity `Error`; no implementation may emit an undocumented code or assign one code to multiple
meanings.

| Code | Stable name and meaning |
|---|---|
| `SFE-AUTH-ROOT-001` | `MissingRootInit`: no root initialization exists. |
| `SFE-AUTH-ROOT-002` | `MultipleRootInit`: more than one root initialization exists. |
| `SFE-AUTH-ROOT-003` | `MissingRootTerminal`: no root `End` or approved terminal `ContinueAsNew` exists. |
| `SFE-AUTH-ROOT-004` | `MultipleRootTerminal`: more than one root generation terminal exists. |
| `SFE-AUTH-PATH-001` | `IncompleteSuccessfulPath`: a reachable successful path does not converge on the generation terminal. |
| `SFE-AUTH-CAP-001` | `CapabilityNotAvailable`: a hand-built/stale graph uses a member outside its selected mode/location. |
| `SFE-AUTH-BRANCH-001` | `DuplicateBranchIdentity`: fixed branch identities collide. |
| `SFE-AUTH-BRANCH-002` | `MissingBranchReturn`: a reachable successful branch/item path has no typed return. |
| `SFE-AUTH-BRANCH-003` | `MultipleBranchReturn`: a branch/item has more than one return terminal. |
| `SFE-AUTH-BRANCH-004` | `EmptyParallelScope`: a fixed root `Parallel` contains no authored branch. |
| `SFE-AUTH-JOIN-001` | `MissingJoin`: a fan-out has no selected join. |
| `SFE-AUTH-JOIN-002` | `InvalidMergeContract`: result/state/merge contracts do not agree. |
| `SFE-AUTH-DECORATOR-001` | `MisplacedDecorator`: a retry/timeout/transient decorator is repeated or has no eligible immediately preceding business step. |
| `SFE-AUTH-DEADLINE-001` | `DuplicateWorkflowDeadline`: `CompleteWithin` is selected more than once; the second call is primary and the first is related. |
| `SFE-AUTH-LIFECYCLE-001` | `SupersededBuilderHandle`: a root builder handle belongs to an earlier authoring epoch or has a required join pending. |
| `SFE-AUTH-LIFECYCLE-002` | `JoinAlreadySelected`: the required join stage has already selected a terminal join operation. |
| `SFE-AUTH-LIFECYCLE-003` | `FrozenAuthoringSession`: the root authoring session has already selected its generation terminal and is immutable. |
| `SFE-AUTH-LIFECYCLE-004` | `ExpiredLexicalBuilderHandle`: a callback-local nested, branch, item, leased, or scope builder escaped its lexical callback. |
| `SFE-AUTH-LIFECYCLE-005` | `ConcurrentAuthoringConflict`: another authoring operation owns the session operation gate. |
| `SFE-AUTH-LOOP-001` | `NonProgressingLoop`: a root loop cycle can repeat without business work, suspension, failure, rollover, or exit. |
| `SFE-AUTH-LEASE-001` | `LeaseAncestryConflict`: acquisition is reachable under a live capacity-reserving lexical ancestor; primary/related locations identify both scopes. |
| `SFE-AUTH-LEASE-003` | `LeaseBlocksContinueAsNew`: rollover is reached before a lexical lease scope exits. |
| `SFE-TYPE-001` | `IncompatibleStateOrResultType`: a hand-built graph has incompatible state/result/output contracts. |
| `SFE-TYPE-002` | `CodecUnsupportedShape`: a required persisted/detached value shape cannot use `orcacore-json-v1`. |
| `SFE-TYPE-003` | `CodecMetadataMissing`: a required declared/transitive value contract is absent from the registered generated metadata context; add the closure and configure before first use. |
| `SFE-LIMIT-001` | `InvalidForEachLimit`: a hand-built fan-out bypasses positive item/concurrency bounds. |
| `SFE-RUN-001` | `NonQuiescentContinueAsNew`: runtime defense rejects rollover while a descendant or owned obligation remains. |
| `SFE-RUN-002` | `LeaseAncestryViolation`: runtime defense terminally fails before queue/pool mutation and suppresses merges/restart loops. |

The complete DAG build catalog is:

| Code | Stable name and meaning |
|---|---|
| `DAG-AUTH-NODE-001` | `DuplicateNodeIdentity`: node identities collide. |
| `DAG-AUTH-DEPENDENCY-001` | `DuplicateDependency`: one node repeats a declared dependency. |
| `DAG-AUTH-DEPENDENCY-002` | `SelfDependency`: a node depends on itself. |
| `DAG-AUTH-DEPENDENCY-003` | `Cycle`: declared edges contain a cycle. |
| `DAG-AUTH-DEPENDENCY-004` | `ForeignPlanReference`: a declared node/dependency reference belongs to another plan. |
| `DAG-AUTH-MAP-001` | `MissingMapInput`: a node has no mapping delegate. |
| `DAG-AUTH-MAP-002` | `DuplicateMapInput`: a node assigns mapping more than once. |

The proposed `OrcaCore.Dag -> OrcaCore.Dag.Hosting` runtime view does not add a diagnostic
code or alter the build catalog. Its evaluator maps ordinary projector/access/type failures
to the existing runtime failure below; the durable bridge decodes successful committed
outputs first and performs codec normalization/commit only after successful evaluation.

Opaque mapper access is not a build diagnostic; it uses runtime node failure code
`DAG_INPUT_MAPPING_INVALID` before mapped-input commit or child start.

`AuthoredLocation.Value` uses exactly `workflow:$` or `dag:$` followed by zero or more
slash-delimited tokens from `n:dddddddd`, `if:true`, `if:false`, `while:body`,
`parallel:dddddddd`, `foreach:body`, `lease:body`, and `dag-node:dddddddd`. Every ordinal is
zero-based and formatted as exactly eight invariant-culture decimal digits. A synthetic root
diagnostic uses the bare mode root. Values contain no localized/message text; primary and related
locations are de-duplicated and sorted by `Value` with ordinal string comparison.

All public `OrcaCoreException` codes and runtime failure projection codes are fixed here:

| Code | Owning failure |
|---|---|
| `WF-DEFINITION-INVALID` | `WorkflowDefinitionException` |
| `WF-WAIT-TIMEOUT` | `WorkflowWaitTimeoutException` |
| `WF-STEP-TIMEOUT` | `StepAttemptTimeoutException` |
| `WF-DEADLINE-EXCEEDED` | `WorkflowDeadlineExceededException` |
| `WF-WAIT-AMBIGUOUS` | `AmbiguousWaitRegistrationException` |
| `WF-STATE-TYPE-MISMATCH` | `WorkflowStateTypeMismatchException` |
| `WF-STATE-UNAVAILABLE` | `WorkflowStateUnavailableException` |
| `WF-LEASE-LOST` | `LeaseLostException` |
| `WF-RESOURCE-POOL-NOT-CONFIGURED` | `ResourcePoolNotConfiguredException` |
| `WF-INSTANCE-NOT-FOUND` | `WorkflowInstanceNotFoundException` |
| `WF-INSTANCE-DEFINITION-MISMATCH` | `WorkflowInstanceDefinitionMismatchException` |
| `WF-DEFINITION-NOT-REGISTERED` | `WorkflowDefinitionNotRegisteredException` |
| `WF-DEFINITION-HOST-INCOMPATIBLE` | `WorkflowDefinitionHostCompatibilityException` |
| `WF-DEFINITION-REGISTRATION-CONFLICT` | `WorkflowDefinitionRegistrationConflictException` |
| `WF-START-IDEMPOTENCY-CONFLICT` | `WorkflowStartIdempotencyConflictException` |
| `WF-OUTPUT-UNAVAILABLE` | `WorkflowOutputUnavailableException` |
| `WF-STEP-UNHANDLED` | normalized non-`OrcaCoreException` step failure |
| `SFE-JOIN-FAILED` | ordered multiple-branch/item aggregate failure |
| `DAG-RUN-NOT-FOUND` | `DagRunNotFoundException` |
| `DAG-RUN-DEFINITION-MISMATCH` | `DagRunDefinitionMismatchException` |
| `DAG-RUN-FAULTED` | `DagRunFaultedException` |
| `DAG-OBSERVER-CAPACITY` | `DagObserverCapacityException` |
| `DAG-RUN-INPUT-CONTRACT-MISMATCH` | `DagRunInputContractMismatchException` |
| `DAG-DEFINITION-REGISTRATION-CONFLICT` | `DagDefinitionRegistrationConflictException` |
| `DAG-START-IDEMPOTENCY-CONFLICT` | `DagStartIdempotencyConflictException` |
| `DAG_INPUT_MAPPING_INVALID` | opaque mapper access/projector failure before child start |
| `CHILD_FAILED`, `CHILD_TIMED_OUT`, `CHILD_TERMINATED`, `CHILD_CANCELLED` | normalized DAG child terminal failure |
| `DEPENDENCY_BLOCKED` | normalized DAG dependency-blocked failure |

`OrcaCoreException` validates a nonblank invariant code containing only uppercase ASCII letters,
digits, hyphen, or underscore. Built-in subclasses bind exactly one code above. Application-derived
subclasses use an `APP-` prefix and a stable code; an `OrcaCoreException` maps directly to
`WorkflowFailure.Code`, while any other unhandled exception maps to `WF-STEP-UNHANDLED`. Raw
exception messages and CLR type names remain diagnostic text and never become protocol identity.

The obsolete point-acquisition repeatable-loop diagnostic is not retained. A lexical
acquisition fully contained in one root-loop iteration is valid and releases before the next
iteration.

No compiler or runtime identifier becomes a parallel public author identity. Adding a new stable
code requires a reviewed matrix amendment and a Phase 0 fixture.

## 17.4 Concurrency and resource lifetimes

```csharp
public sealed class StructuredExecutionHostOptions
{
    public int MaxConcurrentExecutionPathsPerInstance { get; init; }
    public IReadOnlyList<StepExecutionThrottle> StepThrottles { get; init; }
}

public sealed class EphemeralEngineHostOptions
{
    public StructuredExecutionHostOptions StructuredExecution { get; init; }
    public IReadOnlyList<TransientPoolDefinition> TransientPools { get; init; }
    public EphemeralTerminalRetentionPolicy? TerminalRetention { get; init; }
}

public sealed class EphemeralTerminalRetentionPolicy
{
    private EphemeralTerminalRetentionPolicy(
        int maxRetainedInstances, TimeSpan maxAge, TimeSpan sweepInterval);
    public int MaxRetainedInstances { get; }
    public TimeSpan MaxAge { get; }
    public TimeSpan SweepInterval { get; }
    public static EphemeralTerminalRetentionPolicy Create(
        int maxRetainedInstances, TimeSpan maxAge, TimeSpan sweepInterval);
}

public sealed class DurableEngineHostOptions
{
    public StructuredExecutionHostOptions StructuredExecution { get; init; }
    public DurableResourcePoolOptions ResourcePools { get; init; }
    public int ContinuationWorkerConcurrency { get; init; } = 8;
    public int ContinuationMaxRecordsPerInstance { get; init; } = 3;
    public int ContinuationExtraRecordLimit { get; init; } = 4;
    public int ContinuationMaxRecordsPerClaim { get; init; } = 8;
    public int WorkflowEventFailureLimit { get; init; } = 5;
    public DurableHostPolicyOptions OperatingPolicy { get; init; } = new();
}

public sealed class DurableHostPolicyOptions
{
    public TimeSpan OutboxPumpInterval { get; init; } = TimeSpan.FromSeconds(1);
    public int OutboxPumpBatchSize { get; init; } = 100;
    public TimeSpan OutboxClaimLeaseDuration { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan ContinuationPumpInterval { get; init; } = TimeSpan.FromSeconds(1);
    public int ContinuationPumpBatchSize { get; init; } = 100;
    public TimeSpan ContinuationClaimLeaseDuration { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan ExpiredOwnerScanInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ContinuationDrainTimeout { get; init; } = TimeSpan.FromSeconds(25);
    public int ContinuationMaxDriveAttemptsBeforePark { get; init; } = 5;
    public TimeSpan ContinuationInitialFailureBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public int MaxCommandsPerSegment { get; init; } = 64;
    public TimeSpan MaxSegmentDuration { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan TimerSweepInterval { get; init; } = TimeSpan.FromSeconds(1);
    public int TimerSweepBatchSize { get; init; } = 100;
    public TimeSpan TimerClaimLeaseDuration { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan OperationalSweepInterval { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan StuckDetectionThreshold { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan TransientFailureBackoff { get; init; } = TimeSpan.FromSeconds(1);
}

public sealed class DagHostOptions
{
    public int MaxConcurrentNodes { get; init; }
}

public sealed class StepExecutionThrottle
{
    private StepExecutionThrottle(Type stepType, int maxConcurrency);
    public Type StepType { get; }
    public int MaxConcurrency { get; }
    public static StepExecutionThrottle For<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
            System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.Interfaces)]
        TStep>(int maxConcurrency);
}

public sealed class TransientPoolDefinition
{
    private TransientPoolDefinition(TransientPoolName name, int capacity);
    public TransientPoolName Name { get; }
    public int Capacity { get; }
    public static TransientPoolDefinition Create(
        TransientPoolName name,
        int capacity);
}

public sealed class DurableResourcePoolDefinition
{
    private DurableResourcePoolDefinition(
        ResourcePoolName name,
        int capacity,
        TimeSpan reviewAfter);
    public ResourcePoolName Name { get; }
    public int Capacity { get; }
    public TimeSpan ReviewAfter { get; }
    public static DurableResourcePoolDefinition Create(
        ResourcePoolName name,
        int capacity,
        TimeSpan reviewAfter);
}

public sealed class DurableResourcePoolOptions
{
    public ResourceGovernancePartitionId PartitionId { get; init; }
    public IReadOnlyList<DurableResourcePoolDefinition> Pools { get; init; }
}

public sealed record DurableResourcePoolSnapshot(
    ResourcePoolName Name,
    int ConfiguredCapacity,
    int ReservedUnits,
    int ResizeDebt,
    int QueuedRequestCount,
    DateTimeOffset? OldestReviewDeadline);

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

public sealed class ResourceGovernanceRecord
{
    private ResourceGovernanceRecord(
        long sequence,
        string formatId,
        ReadOnlyMemory<byte> payload,
        string checksum);
    public long Sequence { get; }
    public string FormatId { get; }
    public ReadOnlyMemory<byte> Payload { get; }
    public string Checksum { get; }
    public static ResourceGovernanceRecord FromPersisted(
        long sequence,
        string formatId,
        ReadOnlyMemory<byte> payload,
        string checksum);
}

public sealed class ResourceGovernanceHead
{
    private ResourceGovernanceHead(
        ResourceGovernancePartitionId partitionId,
        long version,
        ResourceGovernanceRecord? record);
    public ResourceGovernancePartitionId PartitionId { get; }
    public long Version { get; }
    public ResourceGovernanceRecord? Record { get; }
    public static ResourceGovernanceHead Create(
        ResourceGovernancePartitionId partitionId,
        long version,
        ResourceGovernanceRecord? record);
}

public sealed class ResourceGovernanceStream
{
    private ResourceGovernanceStream(
        long version,
        IReadOnlyList<ResourceGovernanceRecord> records);
    public long Version { get; }
    public IReadOnlyList<ResourceGovernanceRecord> Records { get; }
    public static ResourceGovernanceStream Create(
        long version,
        IReadOnlyList<ResourceGovernanceRecord> records);
}

public abstract record ResourceGovernanceAppendResult
{
    private protected ResourceGovernanceAppendResult();
    public sealed record Committed(long Version) : ResourceGovernanceAppendResult;
    public sealed record Conflict(long ActualVersion) : ResourceGovernanceAppendResult;
}

public interface IDurableResourceGovernanceStore
{
    ValueTask<ResourceGovernanceHead> LoadLatestAsync(
        ResourceGovernancePartitionId partitionId,
        CancellationToken cancellationToken = default);

    ValueTask<ResourceGovernanceStream> LoadAsync(
        ResourceGovernancePartitionId partitionId,
        CancellationToken cancellationToken = default);

    ValueTask<ResourceGovernanceAppendResult> AppendAsync(
        ResourceGovernancePartitionId partitionId,
        long expectedVersion,
        IReadOnlyList<ResourceGovernanceRecord> records,
        CancellationToken cancellationToken = default);
}

public interface ICheckpointGuardedResourceGovernanceStore : IDurableResourceGovernanceStore
{
    ValueTask<ResourceGovernanceAppendResult> AppendIfCurrentAsync(
        ResourceGovernancePartitionId partitionId,
        long expectedVersion,
        IReadOnlyList<ResourceGovernanceRecord> records,
        IReadOnlyDictionary<InstanceId, long> checkpoints,
        CancellationToken cancellationToken = default);

    // Active lease confirmation fences the verified journal head, including a committed wait-match tail.
    // A stale head returns Conflict without committing a governance record.
    ValueTask<ResourceGovernanceAppendResult> AppendIfWorkflowHeadCurrentAsync(
        ResourceGovernancePartitionId partitionId,
        long expectedVersion,
        IReadOnlyList<ResourceGovernanceRecord> records,
        InstanceId instanceId,
        long workflowVersion,
        CancellationToken cancellationToken = default);
}

internal enum DurableResourceLeaseCommitBarrier
{
    WorkflowPendingObligationCommitted,
    GovernanceReservationCommitted,
    WorkflowActivationCommitted,
    GovernanceOwnershipConfirmed
}

internal sealed record DurableResourceLeaseCommitBarrierFact(
    DurableResourceLeaseCommitBarrier Barrier,
    ResourceGovernancePartitionId PartitionId,
    string ObligationId,
    InstanceId InstanceId,
    int Generation,
    string FiberOccurrence,
    string ScopeOccurrence,
    LeaseProtectionToken ProtectionToken,
    long WorkflowVersion,
    long GovernanceVersion,
    IReadOnlyList<DurableResourceLeaseTicketSnapshot> Tickets);

internal interface IDurableResourceLeaseCertificationGate
{
    ValueTask OnPostCommitAsync(
        DurableResourceLeaseCommitBarrierFact fact,
        CancellationToken cancellationToken = default);
}
```

`IDurableResourcePoolManagement.GetAsync` and `ResizeAsync` reject a null pool locally with
`ArgumentNullException` and throw
`ResourcePoolNotConfiguredException` for a well-formed unconfigured pool without provider mutation.
`ResizeAsync` additionally rejects a non-positive `capacity` with `ArgumentOutOfRangeException`
and a null `operationId` with `ArgumentNullException` at the public call. Capacity is strictly
positive in v1; zero is not a drain/delete alias. `Applied`/`Conflict`
therefore remain the exhaustive results only after pool and argument validation succeeds.

Both values are required and positive at host startup. V1 has no
`WorkflowAuthoringOptions`: definition semantics are expressed by typed nodes and host safety
configuration remains outside the authored graph. The host path ceiling is authoritative, so
there is no author-versus-host winner rule or misleading author promise.
`ForEachOptions.MaxConcurrency`
may only tighten that ceiling for its node. Hitting a concurrency ceiling parks admission; it
does not fail the workflow or change authored ordering.
V1 has no independent host-wide workflow-instance/advancement ceiling, untyped general-body
ceiling, fail-fast/capacity-wait-timeout policy, or provider-defined transient-governance SPI.
ContinuationWorkerConcurrency bounds only this pump's ordinary and expired-owner workers. It imposes no general limit on inline advancement or business step concurrency.
Driver segment budgets are a separate fairness mechanism and never end a capacity wait.
`StepExecutionThrottle.For<TStep>` is keyed solely by the exact named step type authored through
`Then<TStep>()`; it does not match assignable/base types or infer a type for an ephemeral lambda.
Several transient pools may be configured, but the single per-step `WithTransientPool` decorator
selects at most one. Host options are programmatically constructed typed objects, copied and
validated immediately. V1 makes no configuration-binder compatibility claim and publishes no
binder DTO/converter/section overload. Null/default collections, zero values other than an explicitly disabled supplemental allowance (ContinuationExtraRecordLimit = 0), duplicate entries,
or missing nested options fail registration/startup and are never silently defaulted or normalized.
Omission of the initialized `OperatingPolicy` property SHALL supply its documented defaults. Explicit null remains invalid. Required structured and resource options remain required. Validate all declared values before any service collection mutation. Own a snapshot of all values and collections. Equivalent repeats including explicit defaults SHALL be idempotent. A different declared value, including a masked limit or `WorkflowEventFailureLimit`, SHALL reject the duplicate without altering the accepted profile. Existing set and keyed collection comparison rules continue to apply. The only zero allowance is grouping's supplemental record limit. No public hosted-service options type, binder or reload path is introduced.
Factory-only authoring values retain their stronger construction-time invariants.

**Durable worker settings**

W (workers), K (records per instance per visit) and B (records per ordinary read) SHALL be positive. E (additional records shared by a pump) SHALL be nonnegative and W + E SHALL fit in Int32. Invalid values SHALL throw `ArgumentOutOfRangeException` with the property name, naming `ContinuationExtraRecordLimit` for sum overflow. Use bounded arithmetic and allocate incrementally with actual work. K = 1 or E = 0 disables supplemental records. B = 1 restricts every ordinary continuation read to one record. Smaller values SHALL cap work without invalidating otherwise valid combinations. The settings apply to one registration until restart. Provide XML remarks, documented ranges, interactions, examples, tuning and rollback guidance. Preserve the existing typed options pattern and no public binder, hosted-service switch, new package or public provider extension.

`Count` means 1 through `Int32.MaxValue`. `Duration` means 1 through 4,294,967,294 whole milliseconds. Use the common finite .NET timer range for this new surface so timeouts never silently round, become infinite or require timer slicing. Narrower ranges below take precedence. Other existing options retain their own rules. These are representability limits. Production choices need workload evidence.

| Property | Default | Range | Consumer and tuning effect |
|---|---:|---|---|
| `OutboxPumpInterval` | 1 s | Duration | Lifecycle, workflow-event and hosted DAG child and ready loops. Lower for less idle dispatch delay at higher query load. |
| `OutboxPumpBatchSize` | 100 | Count | Per outbox request, independently for each loop. Larger batches may leave later deliveries waiting under lease. |
| `OutboxClaimLeaseDuration` | 5 min | Duration | Each new claim on those lanes. Allow for queueing and the slowest dispatch before expiry. |
| `ContinuationPumpInterval` | 1 s | Duration | Periodic ordinary discovery, promotion, inbox and backlog sweep. Wakeups and refill can act sooner. |
| `ContinuationPumpBatchSize` | 100 | Count | Base caller bound for ordinary discovery, recovery, promotion and inbox individually. Smaller batches can increase reads. |
| `ContinuationClaimLeaseDuration` | 5 min | Duration | New ordinary continuation claims including grouped and compatible fallback reads. Short values may cause overlapping attempts. |
| `ExpiredOwnerScanInterval` | 5 s | 1–5,000 ms | Independent scan tick. Keep the document 11 upper bound. Faster discovery costs database work and never overrides an owner. |
| `ContinuationDrainTimeout` | 25 s | 1–4,294,963,294 ms | From first stop signal to cancellation of remaining entered work. Leave four more seconds for conditional cleanup and additional host margin. |
| `ContinuationMaxDriveAttemptsBeforePark` | 5 | Count | Consecutive attributable failures at one unresolved position. One quarantines on the first such failure. |
| `ContinuationInitialFailureBackoff` | 1 s | 1–60,000 ms | First delay, doubles up to 60 s. Higher values slow repeated attempts and reduce churn. |
| `MaxCommandsPerSegment` | 64 | 1–64 | Hard command-admission ceiling. Smaller values increase yields and checkpoint work. Independent decision ceiling retained. |
| `MaxSegmentDuration` | 30 s | Duration | Admission deadline between commands or steps. Longer values permit longer normal visits. Running code can overrun. Allow time for mandatory provider checks before the first command. |
| `TimerSweepInterval` | 1 s | Duration | Lower to reduce idle detection delay for due timers. No change to due time. |
| `TimerSweepBatchSize` | 100 | Count | Per fenced due-timer read. Smaller values can increase lag during bursts. |
| `TimerClaimLeaseDuration` | 5 min | Duration | Per new timer attempt. Include time spent behind other timers in a batch. |
| `OperationalSweepInterval` | 1 min | Duration | Operational observations and scoped reservation recovery sweep. Increasing it can delay maintenance. |
| `StuckDetectionThreshold` | 5 min | Duration | Inactivity for hosted statistics and associated diagnostics. Lower values may flag healthy long-running work. Explicit requests remain independent. |
| `TransientFailureBackoff` | 1 s | Duration | Cancellable pause after a failed guarded service cycle, including hosted DAG loops using that boundary. Unrelated to persisted attempt eligibility. |

Reject a null policy with `ArgumentNullException` naming `OperatingPolicy`. Reject invalid values with `ArgumentOutOfRangeException` naming the member. Reject conflicting worker profiles with `InvalidOperationException` even if their effective limits coincide. Validate before changing registrations. At runtime, compute with checked or saturating arithmetic and allocate in proportion to actual work. Guard clock arithmetic at use. If a timestamp is unrepresentable, fail the operation before persisting an invalid date, report via the existing failure path and preserve recovery.

**Related settings**

- Grouping owns worker concurrency W (8), per-visit record cap K (3), pump-wide supplemental allowance E (4) and per-read cap B (8). W, K and B are positive Int32 values. E is nonnegative and W + E must fit in Int32. E = 0 or K = 1 disables extras. See DR-085–086 and PR-084 for negotiation, fallback and arithmetic.
- The hosted caller ceiling of 100 is the default `ContinuationPumpBatchSize`. B alone cannot raise it. Ordinary reads still use the smaller of B and the current caller allowance, including any smaller fair share. W and E remain aggregate limits. B never constrains timers, recovery, inbox, promotion or external dispatch.
- Required shared work uses min(configured, 32) commands and min(configured, 1 s). Follow-ups use the same time limit and additionally admit at most one command each. A visit allows up to three follow-ups, two dispatch opportunities and one immediate retry admission, subject to earlier yields. Keep required settlement intact. Path and exact step-type limits, resource pool review times and DAG node concurrency remain separate.
- `WorkflowEventFailureLimit` is a positive Int32, default 5. It is saved with new external workflow publications. A changed continuation threshold never changes this limit or inbox retry state.
- Measure time to the first admission, including provider round trips. A valid but undersized deadline can expire before any command on every visit. Watch for repeated budget exhaustion without a committed advance. Raise the budget and restart or use another eligible worker with enough time. If the shared cap binds, reduce decision latency. A retryable wake survives exhaustion.
- Execution grants, physical settlement and workflow timeouts remain independent. Provider time governs durable retry dates and eligibility. Polling and admission settings cannot promise a completion deadline.

The execution-path ceiling has one countable token model. A runnable root, root-`Parallel` branch,
or root-`ForEach` item owns one token. It releases that token when it parks on a wait, delay,
resource request, or join, and reacquires one before it can progress. A root parent releases its
token before admitting fixed branches or items and reacquires one only for the merge/continuation.
Consequently, a ceiling of one cannot deadlock a root fan-out merely because its parent is waiting.
All root fixed branches and root-`ForEach` items share the same per-instance token pool; fixed
branches queue by authored ordinal and items by index.
`ForEachOptions.MaxConcurrency` separately counts admitted nonterminal item scopes, including an
item whose body is parked in a wait, delay, or durable resource request, until that item becomes
terminal. Ordinary token-ignoring
attempts that have been timed out/fenced no longer own a logical path token, but continue holding
their physical step-throttle/transient slot until they return. A leased in-process retry does not
overlap its still-running prior body and retains the same persistent lease obligation.
`DagHostOptions.MaxConcurrentNodes` likewise counts started nonterminal child instances, including
a child parked in a wait, delay, or lease queue, until its node is terminal; a child does not free
DAG admission merely by releasing an in-instance path token. Eligible nodes wait by authored
ordinal.

The following limits are distinct and MUST NOT share names or persistence claims:

`EphemeralTerminalRetentionPolicy.MaxRetainedInstances` is additionally a host-wide count of
eligible retained terminal data across definitions, not any of the execution/admission limits
below. It never evicts accepted active/waiting/unsettled or pinned units to free capacity.
The optional policy defaults to null: accepted instances/keys retain for the host lifetime and
no retention timer exists. The factory rejects count below one, nonpositive age/interval,
interval greater than age or one day, in signature order with parameter-named
`ArgumentOutOfRangeException`. A valid one-tick interval can keep sweeps continuously busy;
choose a practical interval without silent clamping. Registration copies/fingerprints every
value and the enabled state; equal values compose and changed values conflict before mutation.
MG-054–058 define monotonic age, settlement ordering, pins and all ownership stores. Their
aborted-provisional cleanup is mandatory even with the policy omitted.

1. **Per-step execution throttle**: named-step exact-type host-local capacity held only while a
   business-step attempt actually runs; lambdas have no throttle key.
2. **Named transient pool**: ephemeral host-local shared capacity identified by
   `TransientPoolName`; a granted slot is released only when the guarded body stops.
3. **Per-instance execution-path ceiling**: host option
   `MaxConcurrentExecutionPathsPerInstance`; authors cannot raise it. Root fixed `Parallel`
   branches are admitted in authored order. A root `ForEach` node's optional cap composes as the
   lower limit.
4. **DAG-node ceiling**: `MaxConcurrentNodes`, owned by the DAG host and separate from child
   workflow/resource limits.
5. **Durable resource lease**: persisted cross-host logical capacity identified by
   `ResourcePoolName`, held for one lexical acquisition scope, retained through `AmbiguousHeld`
   retry, and protected by exact obligation/ticket/provider-generation identity.

Local structured fibers are cooperative: at most one unfenced attempt owns commit authority for
one workflow instance at a time. Every attempt mutates only its detached copy. Parking one branch
or item releases the instance turn so runnable siblings can progress. A token-ignoring timed-out
body may still run physically against its discarded copy while a retry or sibling progresses;
true simultaneous external work also occurs across workflow instances, DAG child instances, and
external systems.

For durable pools, pending-commit, held, review-marked, ambiguous-held, and quarantined units remain
reserved. Queued, released, and cancelled-before-grant requests reserve zero. Downward resize
may create `max(0, reserved - configured)` no-new-grants debt without revocation. Release may
immediately transfer capacity to a waiter, so global equality with a prior available-capacity
snapshot is not an invariant; exact numeric restoration applies only to an isolated
no-waiter/no-resize case.

A pool review timestamp is a reconciliation deadline, not a lease expiry. It marks and audits
the exact ticket while retaining capacity. A multi-pool grant carries one review deadline per
ticket from that pool's policy; marking one ticket does not release it or rewrite sibling
deadlines. The baseline has no holder renewal and never
reclaims live or ambiguous ownership from elapsed time alone.

`StepExecutionThrottle`, `TransientPoolDefinition`, and every host ceiling except the optional supplemental allowance `ContinuationExtraRecordLimit` (which permits zero) require positive
capacity and reject duplicate names/types at startup. Transient pools are ephemeral host-local
configuration and have no restart claim. Durable pool definitions are durable-host configuration;
`ReviewAfter` is positive and controls when ownership is marked for reconciliation, never when it
is released. `DurableResourcePoolDefinition.Capacity` is immutable creation metadata, while
`DurableResourcePoolSnapshot.ConfiguredCapacity` is the current value in the latest committed state, changed only by
accepted resize operations. First startup creates definitions atomically; later hosts must present
identical name/creation-capacity/review values or fail startup. Restart agreement never compares
host `Capacity` to, or overwrites, the current configured capacity or resize debt.
Capacity changes use idempotent `ResizeAsync`; changing
review policy after creation is deferred. Queue order is fixed FIFO by committed request sequence; v1 has no author/provider
queue-policy plug-in. Downward resize records debt rather than revoking tickets. `ResizeAsync` is
idempotent by its caller-stable operation ID: same ID/same mutation with a stored response
returns the originally recorded `Applied`. A legacy binding genuinely missing that response
returns the historical `Applied` only when the validated latest full state is the poststate of that same operation and proves its original
response; otherwise replay throws `InvalidOperationException` reporting the unavailable original
response without append or mutation. Known same ID/different pool or capacity returns `Conflict`
with recorded and attempted facts and no mutation. Current reads and fresh operation IDs remain
available under the ordinary validation rules.
There is no force-release API. Stop/fence confirmation uses `IDurableResourceLeaseRecovery`.

V1 providers implement one serialized **resource-governance aggregate per configured provider
partition**. That aggregate owns every pool definition, queued atomic multi-pool request,
reservation/ticket, review mark, resize operation, confirmation binding, and tombstone in the
partition. One expected-version append grants all requirements or none, so no cross-pool partial
grant can occur. The workflow/resource handoff is an idempotent reservation protocol, not a false
cross-aggregate transaction: (1) the workflow commits its normalized pending obligation, (2) the
governance aggregate reserves all tickets under the exact instance/generation/scope occurrence,
(3) the workflow commits activation, and (4) governance confirms active ownership. The friend-only
certification gate blocks after each durable commit and before the next protocol command at exact
barriers `WorkflowPendingObligationCommitted`, `GovernanceReservationCommitted`,
`WorkflowActivationCommitted`, and `GovernanceOwnershipConfirmed`. Each immutable fact includes
partition, obligation, instance, generation, fiber/scope occurrence, protection token,
workflow/governance versions, and exact ticket/pool/unit/provider-generation facts. A crash in the
middle leaves capacity reserved; recovery completes or compensates the exact occurrence and never
guesses from time. Certification proves fact equality, no duplicate/ghost ticket, isolated exact
restoration, contended conservation/direct transfer, distinct successor tickets, and resize debt
as the sole permitted over-capacity state. This deterministic friend seam is test-only and never a
public authoring/runtime API. `OrcaCore.Runtime.Protocol` owns the protocol records;
`OrcaCore.Provider.Abstractions.ResourceGovernance.IDurableResourceGovernanceStore` exposes `LoadLatestAsync` for recovery,
`LoadAsync` for explicit history, and one expected-version atomic append for this single aggregate, and provider certification injects a
crash/conflict at every boundary, multi-host contention, atomic multi-pool grant, FIFO admission,
resize debt, quarantine, confirmation, and tombstone retention. A provider that can only append
per-workflow streams does not satisfy v1 durable leasing. Scoped grant and FIFO promotion use
the provider-facing `ICheckpointGuardedResourceGovernanceStore` extension. It additionally
conditions the same governance append on the current versions of the admitted owners'
workflow checkpoints. Cancellation requests advance the owner checkpoint in their commit.
`ResourceGovernanceRecord.FromPersisted` copies payload bytes and validates one positive sequence,
supported protocol format, and checksum. `ResourceGovernanceHead.Create` binds the partition
and version to no record at zero or one matching latest record above zero. An incompatible
head fails recovery before an append. For legacy SQL Server documents PR-017 defines the
available head and its suffix-loss detection limit. The full-history factory `ResourceGovernanceStream.Create` copies non-null records
and requires version zero exactly for an empty stream or a complete ordered sequence `1..Version`
with no gap, duplicate, or reordering. `AppendAsync` copies a non-empty batch numbered consecutively
from `expectedVersion + 1` and commits the complete ordered batch or returns `Conflict`; partial
append is forbidden.
This single serialization point is a deliberate first-release correctness tradeoff for mandatory
EKS scheduling. Future sharding requires an amendment that assigns pools to governance partitions
and forbids or coordinates cross-partition atomic requests; v1 never silently splits one request.

### Ephemeral host shutdown lifetime (PR-041; source candidate under review)

The exact additional namespace/assembly owner is OrcaCore.Hosting in
OrcaCore.Engine.Ephemeral. These seven declarations are the canonical source target,
not compiled/package availability or a change to the authoring-only companion:

```csharp
namespace OrcaCore.Hosting;

public interface IEphemeralWorkflowHostLifetime
{
    ValueTask<EphemeralHostShutdownResult> StopAsync(
        TimeSpan timeout, CancellationToken cancellationToken = default);
}

public abstract class EphemeralHostShutdownResult
{
    private protected EphemeralHostShutdownResult();

    public sealed class Completed : EphemeralHostShutdownResult
    {
        internal Completed();
    }

    public sealed class Incomplete : EphemeralHostShutdownResult
    {
        internal Incomplete(EphemeralHostShutdownIncompleteReason reason, long pendingWorkCount);
        public EphemeralHostShutdownIncompleteReason Reason { get; }
        public long PendingWorkCount { get; }
    }
}

public enum EphemeralHostShutdownIncompleteReason
{
    DeadlineElapsed = 0,
    ObservationCancelled = 1,
    ShutdownFaulted = 2
}

public sealed class EphemeralHostStoppingException : global::OrcaCore.OrcaCoreException
{
    internal EphemeralHostStoppingException();
}

public sealed class EphemeralHostShutdownIncompleteException : global::OrcaCore.OrcaCoreException
{
    internal EphemeralHostShutdownIncompleteException(EphemeralHostShutdownResult.Incomplete result);
    public EphemeralHostShutdownResult.Incomplete Result { get; }
}
```

The result is classes, not records; no generated equality/deconstruction, public
factories/constructors, extra enum values, options or fingerprints are authorized.
Inherited codes are `WF-EPHEMERAL-HOST-STOPPING` and `WF-EPHEMERAL-SHUTDOWN-INCOMPLETE`.

| Shutdown failure code | Runtime-created exception |
|---|---|
| `WF-EPHEMERAL-HOST-STOPPING` | `EphemeralHostStoppingException` |
| `WF-EPHEMERAL-SHUTDOWN-INCOMPLETE` | `EphemeralHostShutdownIncompleteException` |
Exact timeout validation is InfiniteTimeSpan or zero through 4,294,967,294ms by ticks,
then public pre-cancelled token (no effect), then disposal. Zero enters Stopping and
observes immediately; pending finite budgets use monotonic TimeProvider and include
scheduling/cleanup. Decision precedence is accounting fault, stable completion,
observer cancellation, then deadline. An already Completed fast path returns cached
detached data without TimeProvider or observation resources. Hosted entry starts
Stopping even with an exhausted token, returns only for Completed, otherwise throws
the detached incomplete result; it never signals user cancellation inline.

Closed retains ordinary accepted work and may accept pending starts whose initialization
admission won before close. Stopping alone cancels and elects acceptance versus abort.
The observer budget is not a workflow/step deadline, execution-path limit or retained-
data age; Closed retains normal retirement races, Stopping seals/join sweeps, Completed
freezes remaining metadata until disposal. Exact corrected catalogue:
`openspec/changes/add-ephemeral-host-shutdown/artifacts/task-2-1-public-api-2026-10-19.md`.
Source task 3.3 alone updates executable API/compile/package baselines with source.

## 17.5 Package and integration boundary

<!-- dag-public-handle-seam:current -->
The independently implementation-reviewed Task 8.6 facade extends this same friend by exactly the two
internal public-handle constructors listed in §17.2.6. The compiled boundary remains three
non-public types and becomes seventeen members: the fifteen runtime-view members plus those
constructors. Dag owns typed throws and node/output type checks; Dag.Hosting wires handles,
closed public results, snapshots and enum projections; the durable side owns codec/binding
decisions and opaque conflict, failure and fingerprint creation. No friend or package edge is
added. Implementation and canonical synchronization are approved at `b9dcdef7` / `598c6d4`;
the main merge and remediations are approved at `1e960fc4` / `94e9aca5`. Owner-authorized Task 3.2
records Complete activation after the remaining review findings are verified. Earlier approvals
retain their original scope; no independent contract verdict is inferred.
<!-- dag-public-handle-seam:current:end -->


`OrcaCore` is the primary application contracts/authoring package and assembly, not a
dependency-only meta-package. The exhaustive first-release manifest is:

| PackageId / assembly | Tier and owning surface | Direct OrcaCore package dependencies | Packable |
|---|---|---|---:|
| `OrcaCore` | Public application values, authoring, definitions/references, facades/results/errors | none | yes |
| `OrcaCore.Core` | Internal compiler/execution support; no additional supported application surface | `OrcaCore` | yes |
| `OrcaCore.Engine.Ephemeral` | Ephemeral engine role/options and `OrcaCoreEphemeralEngineServiceCollectionExtensions` | `OrcaCore`, `OrcaCore.Core` | yes |
| `OrcaCore.Runtime.Protocol` | Advanced durable command/fact/checkpoint and certification records | `OrcaCore` | yes |
| `OrcaCore.Provider.Abstractions` | Advanced provider ports/commit DTOs/certification | `OrcaCore`, `OrcaCore.Runtime.Protocol` | yes |
| `OrcaCore.Engine.Durable` | Internal durable engine implementation | `OrcaCore`, `OrcaCore.Core`, `OrcaCore.Runtime.Protocol`, `OrcaCore.Provider.Abstractions` | yes |
| `OrcaCore.Durable.Hosting` | Durable engine/ingress roles, options, management/recovery/diagnostics, `OrcaCoreDurableEngineServiceCollectionExtensions` | `OrcaCore`, `OrcaCore.Engine.Durable`, `OrcaCore.Provider.Abstractions` | yes |
| `OrcaCore.Providers.InMemory` | Development/test complete durable provider role | `OrcaCore`, `OrcaCore.Runtime.Protocol`, `OrcaCore.Provider.Abstractions` | yes |
| `OrcaCore.Providers.PostgreSql` | Production complete certified durable provider role and options | `OrcaCore`, `OrcaCore.Runtime.Protocol`, `OrcaCore.Provider.Abstractions` | yes |
| `OrcaCore.Providers.SqlServer` | Experimental complete certified durable provider role and options | `OrcaCore`, `OrcaCore.Runtime.Protocol`, `OrcaCore.Provider.Abstractions` | yes |
| `OrcaCore.Dag` | Public typed DAG authoring/operation contracts; no visualization surface | `OrcaCore` | yes |
| `OrcaCore.Dag.Hosting` | DAG coordinator/registry/options and sole durable child friend bridge | `OrcaCore.Dag`, `OrcaCore.Durable.Hosting` | yes |

CLR namespace and assembly ownership are also exact; an implementation or guard SHALL NOT infer a
different namespace from an unqualified signature sketch:

| Public/internal family | CLR namespace | Owning PackageId / assembly |
|---|---|---|
| Workflow strong values (all §17.2.1 values except `DagNodeId` and `DagRunId`), workflow authoring/definitions/references, ordinary handles/events/results/errors | `OrcaCore` | `OrcaCore` |
| `DagNodeId`, `DagRunId`, DAG authoring/definitions/references/handles/results/errors | `OrcaCore.Dag` | `OrcaCore.Dag` |
| `StructuredExecutionHostOptions`, `StepExecutionThrottle` | `OrcaCore.Hosting` | `OrcaCore` |
| `EphemeralEngineHostOptions`, `EphemeralTerminalRetentionPolicy`, `TransientPoolDefinition`, ephemeral registration extension | `OrcaCore.Hosting` | `OrcaCore.Engine.Ephemeral` |
| Ephemeral lifetime, shutdown result (including nested Completed/Incomplete), incomplete-reason enum and two shutdown exceptions | `OrcaCore.Hosting` | `OrcaCore.Engine.Ephemeral` |
| `DurableEngineHostOptions`, `DurableHostPolicyOptions`, `DurableResourcePoolOptions`, `DurableResourcePoolDefinition`, durable engine/ingress registration extension | `OrcaCore.Hosting` | `OrcaCore.Durable.Hosting` |
| `DagHostOptions`, DAG registration extension | `OrcaCore.Dag.Hosting` | `OrcaCore.Dag.Hosting` |
| Lease/pool statuses, snapshots, closed resize result, governance records/head/stream/append result | `OrcaCore.Runtime.Protocol.ResourceGovernance` | `OrcaCore.Runtime.Protocol` |
| `IDurableResourcePoolManagement`, `IDurableResourceLeaseRecovery`, `IDurableResourceLeaseDiagnostics` | `OrcaCore.Hosting.ResourceLeases` | `OrcaCore.Durable.Hosting` |
| `IDurableResourceGovernanceStore`, `ICheckpointGuardedResourceGovernanceStore` | `OrcaCore.Provider.Abstractions.ResourceGovernance` | `OrcaCore.Provider.Abstractions` |
| Four barrier enum/fact/gate types | `OrcaCore.Engine.Durable.ResourceGovernance` | `OrcaCore.Engine.Durable` (internal) |
| In-memory provider extension | `OrcaCore.Providers.InMemory` | `OrcaCore.Providers.InMemory` |
| PostgreSQL options/extension | `OrcaCore.Providers.PostgreSql` | `OrcaCore.Providers.PostgreSql` |
| SQL Server options/extension | `OrcaCore.Providers.SqlServer` | `OrcaCore.Providers.SqlServer` |

Every direct OrcaCore edge not listed is forbidden. In particular, protocol never references
provider abstractions, application/core never references DAG or advanced packages, providers never
reference an engine, and no OrcaCore package references a companion integration. Provider-native
dependencies remain inside their provider package.

Implementation package boundaries use exact type-safe internal friends so the package split never
forces compiler, execution-kernel, concrete engine, provider, or hosted-loop types into exported
metadata. The first eight of fourteen product grants are listed here. The DAG runtime and five
provider grants below complete the list.

- `OrcaCore -> OrcaCore.Core`, `OrcaCore.Engine.Ephemeral`, and `OrcaCore.Engine.Durable` for
  compile-checked application-owned internal authoring/runtime contracts; these access grants do
  not create reverse package references;
- `OrcaCore -> OrcaCore.Dag` for compiler-created DAG authoring values and the shared canonical
  fingerprint operation; this grant adds no reverse package reference or runtime access;
- `OrcaCore.Core -> OrcaCore.Engine.Ephemeral` and `OrcaCore.Engine.Durable` for the shared internal
  compiler/execution kernel;
- `OrcaCore.Engine.Durable -> OrcaCore.Durable.Hosting` for the internal durable role bootstrap;
- `OrcaCore.Durable.Hosting -> OrcaCore.Dag.Hosting` for the named, versioned internal child-start/
  join contract.

The independently approved ninth friend, `OrcaCore.Dag -> OrcaCore.Dag.Hosting`, is canonical in
independently approved checkpoint `a0da21ba9597e3864a3d4134120fbb0138417bd7` and compiled and independently source-approved at checkpoint `4eb2e8d3a68e0ae7d873bd4f54c53735beefb132`. Its exhaustive internal runtime-view signatures are in §17.2.6 above.
It gives Dag no codec or child-start access and is the source-approved ninth friend alongside the eight previously compiled grants.

The approved eighth product friend, `OrcaCore -> OrcaCore.Dag`, is compiled in the independently
approved Task 8.2 checkpoint `a9f835f939d683500ca231c7ba491ab8eae2aaae` for the five
compiler-created authoring value families and one shared fingerprint operation named in §17.2.6.
Exact friend, non-public type, and member-reference guards remain must-green. It is not a
DAG-to-durable runtime bridge; the existing Durable Hosting to DAG Hosting edge remains the only
such bridge.

These CLR access grants do not create reverse package dependencies or public application/provider
SPIs. Exact owning white-box test friends are `OrcaCore.Core.Tests`,
`OrcaCore.Engine.Ephemeral.Tests`, `OrcaCore.Engine.Durable.Tests`, `OrcaCore.Hosting.Tests`,
`OrcaCore.Providers.PostgreSql.Tests`, and `OrcaCore.Providers.SqlServer.Tests`. The original
cross-package test friend is
`OrcaCore.Engine.Durable -> OrcaCore.ProviderCertification` for the four internal post-commit
barrier types. Acceptance, behavior-scenario, compile-fixture, and integration assemblies receive
no friend access.

For the instance ownership amendment, OrcaCore.Provider.Abstractions grants internal access
only to OrcaCore.Engine.Durable, OrcaCore.Durable.Hosting, OrcaCore.Providers.InMemory,
OrcaCore.Providers.PostgreSql and OrcaCore.Providers.SqlServer for the private execution
authority, claim and disposition protocols, and OrcaCore.ProviderCertification for
the corresponding provider tests. Enforce the exact friend list. No new package reference,
public port, application capability, DAG access to these protocols or reverse dependency is
authorized. Every other friend is forbidden. Further grants require reviewed amendment.

Phase 0 packs every manifest entry at exact verification version `0.0.0-phase0` into repository-local
feed `artifacts/phase0-packages`. Clean fixtures use only `PackageReference` and that feed: no
`ProjectReference`, source inclusion, loose DLL, undeclared package ID, or repository build output.
`OrcaCore.Runtime.Protocol` and `OrcaCore.Provider.Abstractions` are advanced packages for
provider/custom-host implementers; ordinary applications do not directly select them or expose
their types in application signatures.

The seven host role entry points and four event mapping overloads are exact and role-specific.

```csharp
namespace OrcaCore.Hosting
{
    public static class OrcaCoreEphemeralEngineServiceCollectionExtensions
    {
        public static OrcaCoreEphemeralEngineBuilder AddOrcaCoreEphemeralEngine(
            this IServiceCollection services,
            EphemeralEngineHostOptions options);
    }

    public static class OrcaCoreDurableEngineServiceCollectionExtensions
    {
        public static OrcaCoreDurableEngineBuilder AddOrcaCoreDurableEngine(
            this IServiceCollection services,
            DurableEngineHostOptions options);

        public static IServiceCollection AddOrcaCoreDurableEventIngress(
            this IServiceCollection services);
        public static IServiceCollection AddOrcaCoreEventReader(
            this IServiceCollection services, WorkflowEventContract contract);
        public static IServiceCollection AddOrcaCoreEventReader<T>(
            this IServiceCollection services, WorkflowEventContract<T> contract);
        public static IServiceCollection AddOrcaCoreEventWriter(
            this IServiceCollection services, WorkflowEventContract contract);
        public static IServiceCollection AddOrcaCoreEventWriter<T>(
            this IServiceCollection services, WorkflowEventContract<T> contract);
    }

    public sealed class OrcaCoreEphemeralEngineBuilder
    {
        internal OrcaCoreEphemeralEngineBuilder(IServiceCollection services);
        public OrcaCoreEphemeralEngineBuilder AddWorkflow<TInput>(
            EphemeralWorkflowDefinition<TInput> definition);
        public OrcaCoreEphemeralEngineBuilder AddWorkflow<TInput, TOutput>(
            EphemeralWorkflowDefinition<TInput, TOutput> definition);
    }

    public sealed class OrcaCoreDurableEngineBuilder
    {
        internal OrcaCoreDurableEngineBuilder(IServiceCollection services);
        public OrcaCoreDurableEngineBuilder AddWorkflow<TInput>(
            DurableWorkflowDefinition<TInput> definition);
        public OrcaCoreDurableEngineBuilder AddWorkflow<TInput, TOutput>(
            DurableWorkflowDefinition<TInput, TOutput> definition);
    }
}

namespace OrcaCore.Providers.InMemory
{
    public static class OrcaCoreInMemoryProviderServiceCollectionExtensions
    {
        public static IServiceCollection AddOrcaCoreInMemoryDurableProvider(
            this IServiceCollection services);
    }
}

namespace OrcaCore.Providers.PostgreSql
{
    public sealed class PostgreSqlDurableProviderOptions
    {
        public PostgreSqlDurableProviderOptions(
            string connectionString,
            string schema);
        public string ConnectionString { get; }
        public string Schema { get; }
    }

    public static class OrcaCorePostgreSqlProviderServiceCollectionExtensions
    {
        public static IServiceCollection AddOrcaCorePostgreSqlDurableProvider(
            this IServiceCollection services,
            PostgreSqlDurableProviderOptions options);
    }
}

namespace OrcaCore.Providers.SqlServer
{
    public sealed class SqlServerDurableProviderOptions
    {
        public SqlServerDurableProviderOptions(
            string connectionString,
            string schema);
        public string ConnectionString { get; }
        public string Schema { get; }
    }

    public static class OrcaCoreSqlServerProviderServiceCollectionExtensions
    {
        public static IServiceCollection AddOrcaCoreSqlServerDurableProvider(
            this IServiceCollection services,
            SqlServerDurableProviderOptions options);
    }
}

namespace OrcaCore.Dag.Hosting
{
    public static class OrcaCoreDagHostingServiceCollectionExtensions
    {
        public static IServiceCollection AddOrcaCoreDag(
            this IServiceCollection services,
            DagHostOptions options);
    }
}
```

Engine/provider registration copies and validates programmatically constructed options immediately,
registers the selected hosted loops, and is idempotent only for the same role/options; conflicting
duplicate registration fails startup. V1 publishes no configuration-binder DTO/converter/section
overload. One service provider cannot select both ephemeral and durable engines: mixed engine roles
fail deterministically rather than making registry or ingress ownership implicit.
Durable-engine startup requires exactly one complete certified provider role set and the configured
resource-governance partition. `AddOrcaCoreDurableEventIngress` is the definition-less callback
role: it exposes `IWorkflowEventIngress` and durable inbox/start-intent/continuation handoff but registers no
definition registry, execution worker, timer/reconciliation loop, or DAG coordinator. The durable
engine includes ingress and owns progression; registering callback-only ingress beside that engine
is rejected. `AddOrcaCoreEphemeralEngine` registers only process-local wait matching and no durable
ingress contract; the durable engine/ingress role registers `IWorkflowEventIngress`.
The in-memory durable provider is development/test-only and makes no process-restart claim.
`AddOrcaCorePostgreSqlDurableProvider` and `AddOrcaCoreSqlServerDurableProvider` each supply one
complete independently certified durable role set. PostgreSQL is the v1 production target and SQL Server is experimental. Each provider's required nonblank
`ConnectionString` and `Schema` are copied and validated before any partial service registration.
Applications never register individual runtime-protocol ports.
`AddOrcaCoreDag` requires the durable-engine role and adds only the DAG coordinator/registry. There
is no catch-all `AddOrcaCore`, `AddOrcaCoreHostedServices`, second hosted-service toggle, implicit
mode selection, serializer replacement hook, binder overload, or partial provider-role shortcut.

The companion scheduler/integration project may remain in `OrcaCore.slnx` for v1. It owns
Kubernetes clients and `batch/v1 Job` objects, AWS authentication/discovery if required,
manifests, namespaces, cluster targets, watcher/reconciler deployment, job-specific DTOs, and
operator policy. No Kubernetes/AWS/job-system type or SDK appears in an OrcaCore public
signature or dependency closure. Standard Kubernetes access does not require an AWS package;
AWS-specific code is added only for a concrete AWS capability.

A durable typed step may make a short, bounded, idempotent create-or-observe API call using
`StepOperationId` and, inside a lease scope, `LeaseProtectionToken`. The external workload runs
outside the step. A watcher reports a normalized event with one caller-stable `EventId` reused
on redelivery. When that terminal report proves protected work stopped, the workflow keeps the
`Wait` and the immediately following validation inside the same lease; it validates the payload,
Kubernetes Job UID, `StepOperationId`, `LeaseProtectionToken`, and terminality before lexical
release. An invalid or unproven report preserves ambiguity/quarantine. A trusted reconciler stops
protected work and confirms the generic lease token.
OrcaCore guarantees stable identity, invocation subject to DU-056, event deduplication, and exact
lease accounting; it does not claim exactly-once external API calls or external fence
enforcement.

PR-041's seven-type family is implemented in the engine-owned source candidate, not a new
package or dependency. The existing ephemeral role reserves one singleton lifetime
per root, identical through scopes. Equal options remain idempotent; an application
descriptor for it before first role registration fails ArgumentException for services
before mutation. Later manual replacement is unsupported. One application owner
retains the actual provider/host/scopes on Incomplete and serializes disposal after
Completed and other hosted stops. Generic Host drain needs a later-registered
application drainer and sequential stops with one shared shutdown budget; an explicit
host owner or app-gated plain-DI owner can drain pending starts/handles before stop.
No role toggle, close-only method, host option, fingerprint or new friend is added.

## 17.6 Explicitly deferred or removed surface

Deferred capabilities are scored against the authoring shapes they restore, not against their
individual appeal. As of 2026-07-28 the v1 residue is unbounded data-dependent repetition, plus
the budget and observation preconditions under which root-only encodings substitute for nested
ones. Conditional/finite `ContinueAsNew` restores the former at the generation level and is the
cheapest such recovery; nested `While` restores unbounded per-unit iteration. Nested `Parallel`
restores neither and was declined on that basis.

**Re-entry bar for nested fan-out.** A concrete workload must demonstrate material latency,
throughput, memory, or **budget-acceptance** failure against **every applicable root-only
encoding**. A definition rejected by `MaxItems`, parent-state, payload, or snapshot limits under
every applicable encoding, but acceptable when nested, qualifies as budget-acceptance evidence.
It is not claimed that the root-only encodings preserve every bounded workload.

Deferred capabilities remain design-visible but have no public member, alias, obsolete
tombstone, empty implementation, reflection-visible placeholder, or compile fixture that
pretends they ship:

| Capability | Why deferred | Required future amendment |
|---|---|---|
| `WhenFirst` | Loser cancellation and residual protected work are not yet closed. | Winner/tie rule, loser fate, merge/failure contract, lease interaction. |
| Saga | Compensation/recovery/remediation would enlarge the first-release state machine. | Typed action/result API, durable reverse progression, failure/remediation, restart evidence. |
| Public `RunExternalJob` | Kubernetes can use ordinary typed steps; a generic protocol is not yet justified. | Typed request/result, dispatch/outbox topology, identity, timeout/stop, report dedup, resource bracket. |
| Public `RunChild`/`RunChildren` | DAG needs internal child orchestration, not a general provisional fluent member. | Typed parent/child mapping, cancellation, group results, public failure policy. |
| Nested `While` | Re-entry analysis and usability can wait. | Exact allowed nesting and compiler/runtime evidence. |
| Nested `Parallel` | Reviewed 2026-07-28 and declined for v1. Tagged-item flattening and sequential staging cover common cases under explicit budget/dependency/observation preconditions; nesting primarily removes barriers and does not solve unbounded data-dependent repetition. | A measured latency/throughput case the sanctioned encodings cannot meet; exact allowed locations; recursive identity and token/admitted-item semantics; merge/failure behavior; lease interaction; a sound conditional progress contract; occurrence provenance as an ancestry path; and compiler/runtime evidence. |
| Nested `ForEach` | Multilevel dynamic expansion complicates limits and recovery. | Combined item bounds, identity, admission, payload and merge rules. |
| Conditional/finite `ContinueAsNew` | V1's root form is an unconditional/perpetual generation terminal. | A root-only conditional terminal shape, finite path validation, output/lineage semantics, and deadline behavior. |
| Durable lambda steps | Delegate identity/capture/versioning is unsafe for persisted definitions. | Stable code identity and replay/version contract. |
| Definition-wide retry | Reset/state/output semantics are unresolved. | Reset point, retained input/state, attempt identity, terminal policy. |
| Failed-instance/step management retry | Reopening a terminal instance conflicts with immutable terminal history. | New-generation identity, retained input/state, output invalidation, lineage, authorization. |
| Public pause/resume/archive/purge | Not required for the first scheduler release and easy to confuse with waits, terminality, or provider retention. | Authorization, lifecycle transitions, retention/reference safety, provider certification. |
| Workflow-authored `Cancel` | Self-cancellation adds no value over explicit failure/output in v1. | Target semantics, terminal outcome, descendant/lease cleanup, authorization. |

`WaitLong` and author `Yield` are removed rather than deferred: their useful behavior is owned
by durable `Wait` residency and the runtime's internal execution quantum. Their names must be
absent from public assemblies after the v1 refactor.

## 17.7 Registration, continuation, and application projections

```csharp
public enum WorkflowMode { Ephemeral, Durable }

public enum WorkflowInstanceStatus
{
    Pending,
    Running,
    Waiting,
    CancellationRequested,
    Completed,
    Failed,
    TimedOut,
    Cancelled,
    Terminated
}

public sealed class DefinitionRegistrationConflict
{
    internal DefinitionRegistrationConflict(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        DefinitionFingerprint existingFingerprint,
        DefinitionFingerprint attemptedFingerprint);
    public DefinitionId DefinitionId { get; }
    public DefinitionVersion DefinitionVersion { get; }
    public DefinitionFingerprint ExistingFingerprint { get; }
    public DefinitionFingerprint AttemptedFingerprint { get; }
}

public abstract record DefinitionHostCompatibilityFailure
{
    private protected DefinitionHostCompatibilityFailure();

    public sealed record EngineModeMismatch(
        WorkflowMode HostMode,
        WorkflowMode DefinitionMode) : DefinitionHostCompatibilityFailure;

    public sealed record MissingTransientPools(
        IReadOnlyList<TransientPoolName> PoolNames) : DefinitionHostCompatibilityFailure;

    public sealed record MissingDurableResourcePools(
        IReadOnlyList<ResourcePoolName> PoolNames) : DefinitionHostCompatibilityFailure;

    public sealed record ExecutionResources(
        IReadOnlyList<ExecutionResourceIssue> Issues) : DefinitionHostCompatibilityFailure;

    public sealed record MissingWorkflowEventDispatcher
        : DefinitionHostCompatibilityFailure;
}

public sealed class StartIdempotencyConflict
{
    internal StartIdempotencyConflict(
        StartIdempotencyKey key,
        DefinitionId existingDefinitionId,
        DefinitionVersion existingDefinitionVersion,
        DefinitionFingerprint existingDefinitionFingerprint,
        PayloadFingerprint existingInputFingerprint,
        DefinitionId attemptedDefinitionId,
        DefinitionVersion attemptedDefinitionVersion,
        DefinitionFingerprint attemptedDefinitionFingerprint,
        PayloadFingerprint attemptedInputFingerprint);
    public StartIdempotencyKey Key { get; }
    public DefinitionId ExistingDefinitionId { get; }
    public DefinitionVersion ExistingDefinitionVersion { get; }
    public DefinitionFingerprint ExistingDefinitionFingerprint { get; }
    public PayloadFingerprint ExistingInputFingerprint { get; }
    public DefinitionId AttemptedDefinitionId { get; }
    public DefinitionVersion AttemptedDefinitionVersion { get; }
    public DefinitionFingerprint AttemptedDefinitionFingerprint { get; }
    public PayloadFingerprint AttemptedInputFingerprint { get; }
}

public sealed class WorkflowDefinitionRegistrationConflictException : OrcaCoreException
{
    internal WorkflowDefinitionRegistrationConflictException(
        DefinitionRegistrationConflict conflict);
    public DefinitionRegistrationConflict Conflict { get; }
}

public sealed class WorkflowDefinitionNotRegisteredException : OrcaCoreException
{
    internal WorkflowDefinitionNotRegisteredException(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        DefinitionFingerprint definitionFingerprint);
    public DefinitionId DefinitionId { get; }
    public DefinitionVersion DefinitionVersion { get; }
    public DefinitionFingerprint DefinitionFingerprint { get; }
}

public sealed class WorkflowDefinitionHostCompatibilityException : OrcaCoreException
{
    internal WorkflowDefinitionHostCompatibilityException(
        DefinitionHostCompatibilityFailure failure);
    public DefinitionHostCompatibilityFailure Failure { get; }
}

public sealed class WorkflowStartIdempotencyConflictException : OrcaCoreException
{
    internal WorkflowStartIdempotencyConflictException(
        StartIdempotencyConflict conflict);
    public StartIdempotencyConflict Conflict { get; }
}

public sealed class WorkflowInstanceNotFoundException : OrcaCoreException
{
    internal WorkflowInstanceNotFoundException(InstanceId instanceId);
    public InstanceId InstanceId { get; }
}

public sealed class WorkflowInstanceDefinitionMismatchException : OrcaCoreException
{
    internal WorkflowInstanceDefinitionMismatchException(
        InstanceId instanceId,
        DefinitionId expectedDefinitionId,
        DefinitionId actualDefinitionId);
    public InstanceId InstanceId { get; }
    public DefinitionId ExpectedDefinitionId { get; }
    public DefinitionId ActualDefinitionId { get; }
}

public abstract record WorkflowRegistrationResult<TDefinitionHandle>
{
    private protected WorkflowRegistrationResult();
    public TDefinitionHandle GetHandleOrThrow();
    public sealed record Registered(
        TDefinitionHandle Handle) : WorkflowRegistrationResult<TDefinitionHandle>;
    public sealed record Conflict(
        DefinitionRegistrationConflict Error) : WorkflowRegistrationResult<TDefinitionHandle>;
    public sealed record HostIncompatible(
        DefinitionHostCompatibilityFailure Error)
        : WorkflowRegistrationResult<TDefinitionHandle>;
}

public abstract record WorkflowStartResult<TInstanceHandle>
{
    private protected WorkflowStartResult();
    public TInstanceHandle GetHandleOrThrow();
    public sealed record Accepted(
        TInstanceHandle Handle,
        bool WasExisting) : WorkflowStartResult<TInstanceHandle>;
    public sealed record Conflict(
        StartIdempotencyConflict Error) : WorkflowStartResult<TInstanceHandle>;
}

public interface IWorkflowDefinitionRegistry
{
    WorkflowRegistrationResult<EphemeralDefinitionHandle<TInput>> Register<TInput>(
        EphemeralWorkflowDefinition<TInput> definition);
    WorkflowRegistrationResult<EphemeralDefinitionHandle<TInput, TOutput>> Register<TInput, TOutput>(
        EphemeralWorkflowDefinition<TInput, TOutput> definition);
    WorkflowRegistrationResult<DurableDefinitionHandle<TInput>> Register<TInput>(
        DurableWorkflowDefinition<TInput> definition);
    WorkflowRegistrationResult<DurableDefinitionHandle<TInput, TOutput>> Register<TInput, TOutput>(
        DurableWorkflowDefinition<TInput, TOutput> definition);
    EphemeralDefinitionHandle<TInput> GetRequiredHandle<TInput>(
        EphemeralWorkflowRef<TInput> reference);
    EphemeralDefinitionHandle<TInput, TOutput> GetRequiredHandle<TInput, TOutput>(
        EphemeralWorkflowRef<TInput, TOutput> reference);
    DurableDefinitionHandle<TInput> GetRequiredHandle<TInput>(
        DurableWorkflowRef<TInput> reference);
    DurableDefinitionHandle<TInput, TOutput> GetRequiredHandle<TInput, TOutput>(
        DurableWorkflowRef<TInput, TOutput> reference);
}

public sealed class EphemeralDefinitionHandle<TInput>
{
    internal EphemeralDefinitionHandle();
    public DefinitionId DefinitionId { get; }
    public DefinitionVersion DefinitionVersion { get; }
    public DefinitionFingerprint DefinitionFingerprint { get; }
    public ValueTask<WorkflowStartResult<WorkflowInstanceHandle>> StartOrGetAsync(
        TInput input,
        StartIdempotencyKey idempotencyKey,
        CancellationToken cancellationToken = default);
    public ValueTask<WorkflowInstanceHandle> GetInstanceAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken = default);
}

public sealed class EphemeralDefinitionHandle<TInput, TOutput>
{
    internal EphemeralDefinitionHandle();
    public DefinitionId DefinitionId { get; }
    public DefinitionVersion DefinitionVersion { get; }
    public DefinitionFingerprint DefinitionFingerprint { get; }
    public ValueTask<WorkflowStartResult<WorkflowInstanceHandle<TOutput>>> StartOrGetAsync(
        TInput input,
        StartIdempotencyKey idempotencyKey,
        CancellationToken cancellationToken = default);
    public ValueTask<WorkflowInstanceHandle<TOutput>> GetInstanceAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken = default);
}

public sealed class DurableDefinitionHandle<TInput>
{
    internal DurableDefinitionHandle();
    public DefinitionId DefinitionId { get; }
    public DefinitionVersion DefinitionVersion { get; }
    public DefinitionFingerprint DefinitionFingerprint { get; }
    public ValueTask<WorkflowStartResult<WorkflowInstanceHandle>> StartOrGetAsync(
        TInput input,
        StartIdempotencyKey idempotencyKey,
        CancellationToken cancellationToken = default);
    public ValueTask<WorkflowInstanceHandle> GetInstanceAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken = default);
}

public sealed class DurableDefinitionHandle<TInput, TOutput>
{
    internal DurableDefinitionHandle();
    public DefinitionId DefinitionId { get; }
    public DefinitionVersion DefinitionVersion { get; }
    public DefinitionFingerprint DefinitionFingerprint { get; }
    public ValueTask<WorkflowStartResult<WorkflowInstanceHandle<TOutput>>> StartOrGetAsync(
        TInput input,
        StartIdempotencyKey idempotencyKey,
        CancellationToken cancellationToken = default);
    public ValueTask<WorkflowInstanceHandle<TOutput>> GetInstanceAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken = default);
}

public sealed record ActiveWaitSnapshot(
    WaitId WaitId,
    AuthoredLocation AuthoredLocation,
    WorkflowEventContract? EventContract,
    CorrelationId? CorrelationId,
    DateTimeOffset RegisteredAt,
    DateTimeOffset? Deadline,
    EventName? SubscriptionName,
    IReadOnlyList<WorkflowEventContract> SubscriptionContracts);

public sealed record WorkflowInstanceSnapshot(
    InstanceId InstanceId,
    WorkflowMode Mode,
    DefinitionId DefinitionId,
    DefinitionVersion DefinitionVersion,
    DefinitionFingerprint DefinitionFingerprint,
    WorkflowInstanceStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    WorkflowOutcomeName? Outcome,
    WorkflowFailure? Failure,
    IReadOnlyList<ActiveWaitSnapshot> ActiveWaits);

public abstract record WorkflowOutputResult<TOutput>
{
    private protected WorkflowOutputResult();
    public sealed record Pending : WorkflowOutputResult<TOutput>;
    public sealed record Available(TOutput Output) : WorkflowOutputResult<TOutput>;
    public sealed record Unavailable(
        WorkflowInstanceStatus Status,
        WorkflowFailure? Failure) : WorkflowOutputResult<TOutput>;
}

public sealed class WorkflowOutputUnavailableException : OrcaCoreException
{
    internal WorkflowOutputUnavailableException(
        WorkflowInstanceStatus status,
        WorkflowFailure? failure);
    public WorkflowInstanceStatus Status { get; }
    public WorkflowFailure? Failure { get; }
}

public enum WorkflowCancellationRequestStatus
{
    Requested,
    AlreadyRequested,
    AlreadyTerminal
}

public enum WorkflowTerminationStatus
{
    Terminated,
    AlreadyTerminal
}

public class WorkflowInstanceHandle
{
    internal WorkflowInstanceHandle(InstanceId instanceId);
    public InstanceId InstanceId { get; }
    public ValueTask<WorkflowInstanceSnapshot> GetSnapshotAsync(
        CancellationToken cancellationToken = default);
    public ValueTask<WorkflowInstanceSnapshot> WaitForTerminalAsync(
        CancellationToken cancellationToken = default);
    public ValueTask<TState> GetStateAsync<TState>(
        CancellationToken cancellationToken = default);
    public ValueTask<WorkflowCancellationRequestStatus> RequestCancellationAsync(
        CancellationToken cancellationToken = default);
    public ValueTask<WorkflowTerminationStatus> TerminateAsync(
        CancellationToken cancellationToken = default);
    public ValueTask WaitForSettlementAsync(
        CancellationToken cancellationToken = default);
}

public sealed class WorkflowInstanceHandle<TOutput> : WorkflowInstanceHandle
{
    internal WorkflowInstanceHandle(InstanceId instanceId);
    public ValueTask<WorkflowOutputResult<TOutput>> GetOutputAsync(
        CancellationToken cancellationToken = default);

    public ValueTask<TOutput> WaitForOutputAsync(
        CancellationToken cancellationToken = default);
}

public static class WorkflowStartResultExtensions
{
    public static ValueTask<TOutput> WaitForOutputAsync<TOutput>(
        this WorkflowStartResult<WorkflowInstanceHandle<TOutput>> start,
        CancellationToken cancellationToken = default);
}

public class WorkflowEventContract : IEquatable<WorkflowEventContract>
{
    private protected WorkflowEventContract(
        EventName eventName,
        EventContractVersion version);
    public EventName EventName { get; }
    public EventContractVersion Version { get; }
    public static WorkflowEventContract Create(
        EventName eventName,
        EventContractVersion version);
}

public sealed class WorkflowEventContract<TPayload> : WorkflowEventContract
{
    private WorkflowEventContract(
        EventName eventName,
        EventContractVersion version);
    public static new WorkflowEventContract<TPayload> Create(
        EventName eventName,
        EventContractVersion version);
}

public abstract record WorkflowEventRoute
{
    private protected WorkflowEventRoute();
    public sealed record Direct(InstanceId InstanceId) : WorkflowEventRoute;
    public sealed record Correlation(DefinitionId DefinitionId) : WorkflowEventRoute;
    public sealed record DefinitionFanout(DefinitionId DefinitionId) : WorkflowEventRoute;
    public sealed record Subscriptions(DefinitionId? ReplyDefinitionId = null) : WorkflowEventRoute;
    public sealed record StartOrDeliver<TInput>(
        DefinitionId DefinitionId,
        DefinitionVersion DefinitionVersion,
        StartIdempotencyKey StartIdempotencyKey,
        TInput WorkflowInput) : WorkflowEventRoute;
}

public class WorkflowInboundEvent
{
    private protected WorkflowInboundEvent(
        WorkflowEventContract eventContract,
        EventId eventId,
        CorrelationId correlationId,
        EventId? causationEventId,
        DateTimeOffset occurredAt,
        WorkflowEventRoute route);
    public WorkflowEventContract EventContract { get; }
    public EventId EventId { get; }
    public CorrelationId CorrelationId { get; }
    public EventId? CausationEventId { get; }
    public DateTimeOffset OccurredAt { get; }
    public WorkflowEventRoute Route { get; }
    public static WorkflowInboundEvent Create(
        WorkflowEventContract eventContract,
        EventId eventId,
        CorrelationId correlationId,
        EventId? causationEventId,
        DateTimeOffset occurredAt,
        WorkflowEventRoute route);
}

public sealed class WorkflowInboundEvent<TPayload> : WorkflowInboundEvent
{
    private WorkflowInboundEvent(
        WorkflowEventContract<TPayload> eventContract,
        EventId eventId,
        CorrelationId correlationId,
        EventId? causationEventId,
        DateTimeOffset occurredAt,
        WorkflowEventRoute route,
        TPayload payload);
    public new WorkflowEventContract<TPayload> EventContract { get; }
    public TPayload Payload { get; }
    public static WorkflowInboundEvent<TPayload> Create(
        WorkflowEventContract<TPayload> eventContract,
        EventId eventId,
        CorrelationId correlationId,
        EventId? causationEventId,
        DateTimeOffset occurredAt,
        WorkflowEventRoute route,
        TPayload payload);
}

public abstract record WorkflowEventAcceptanceRejection
{
    private protected WorkflowEventAcceptanceRejection();
    public sealed record EventConflict : WorkflowEventAcceptanceRejection;
    public sealed record DirectInstanceNotFound : WorkflowEventAcceptanceRejection;
    public sealed record DirectInstanceTerminal : WorkflowEventAcceptanceRejection;
    public sealed record StartConflict(
        StartIdempotencyConflict Conflict) : WorkflowEventAcceptanceRejection;
    public sealed record FanoutLimitExceeded : WorkflowEventAcceptanceRejection;
}

public abstract record WorkflowEventAcceptanceResult
{
    private protected WorkflowEventAcceptanceResult();
    public sealed record Accepted : WorkflowEventAcceptanceResult;
    public sealed record Duplicate : WorkflowEventAcceptanceResult;
    public sealed record Rejected(
        WorkflowEventAcceptanceRejection Reason) : WorkflowEventAcceptanceResult;
}

public sealed class WorkflowOutboundEvent
{
    internal WorkflowOutboundEvent(
        WorkflowEventContract eventContract,
        EventId eventId,
        CorrelationId correlationId,
        EventId? causationEventId,
        DateTimeOffset occurredAt,
        InstanceId originInstanceId,
        DefinitionId originDefinitionId,
        DefinitionVersion originDefinitionVersion,
        ReadOnlyMemory<byte> payload);
    public WorkflowEventContract EventContract { get; }
    public EventId EventId { get; }
    public CorrelationId CorrelationId { get; }
    public EventId? CausationEventId { get; }
    public DateTimeOffset OccurredAt { get; }
    public InstanceId OriginInstanceId { get; }
    public DefinitionId OriginDefinitionId { get; }
    public DefinitionVersion OriginDefinitionVersion { get; }
    public TPayload GetPayload<TPayload>(WorkflowEventContract<TPayload> eventContract);
}

public sealed class WorkflowEventDispatchFailure
{
    private WorkflowEventDispatchFailure(string code, string? detail);
    public string Code { get; }
    public string? Detail { get; }
    public static WorkflowEventDispatchFailure Create(string code, string? detail = null);
}

public abstract record WorkflowEventDispatchResult
{
    private protected WorkflowEventDispatchResult();
    public sealed record Succeeded : WorkflowEventDispatchResult;
    public sealed record RetryableFailure(
        WorkflowEventDispatchFailure Failure) : WorkflowEventDispatchResult;
    public sealed record PermanentFailure(
        WorkflowEventDispatchFailure Failure) : WorkflowEventDispatchResult;
}
```

Both Durable handle forms support `WaitForTerminalAsync` under MG-085 and PR-091. It returns the committed final snapshot even for unsuccessful outcomes. It does not guarantee observation of any intermediate registration, output availability or physical settlement. Ephemeral handles support their existing settlement wait and reject terminal observation under PR-091.

The durable hosting interfaces are owned by `OrcaCore.Durable.Hosting`:

```csharp
namespace OrcaCore.Durable.Hosting;

public interface IWorkflowEventIngress
{
    ValueTask<WorkflowEventAcceptanceResult> AcceptAsync(
        WorkflowInboundEvent inboundEvent,
        CancellationToken cancellationToken = default);
    ValueTask<WorkflowEventAcceptanceResult> AcceptAsync<TPayload>(
        WorkflowInboundEvent<TPayload> inboundEvent,
        CancellationToken cancellationToken = default);
}

public interface IWorkflowEventDispatcher
{
    ValueTask<WorkflowEventDispatchResult> DispatchAsync(
        WorkflowOutboundEvent outboundEvent,
        CancellationToken cancellationToken = default);
}
```

The four definition and definition-reference types expose `Mode`, `DefinitionId`,
`DefinitionVersion`, and `DefinitionFingerprint`; resultful types additionally expose their output
type through the generic contract. They expose immutable authored metadata but no executable plan.
Registration is explicit per host. Before registry mutation or fingerprint comparison, it
validates compatibility with the
selected host. A mode mismatch returns `HostIncompatible` carrying `EngineModeMismatch` and does
not inspect pool references. A matching ephemeral definition returns `HostIncompatible` carrying
`MissingTransientPools` when any authored transient pool is absent; a matching durable definition
returns `HostIncompatible` carrying `MissingDurableResourcePools` for
any statically authored lease request that references an absent durable pool. Missing-name lists
are non-empty immutable distinct values sorted by ordinal name. Selector-produced durable requests
are validated at runtime as specified in 17.2.5. A compatibility failure performs no registry or
provider mutation. `GetHandleOrThrow()` on `HostIncompatible` throws
`WorkflowDefinitionHostCompatibilityException` carrying the unchanged failure value.
Once compatibility succeeds, repeat registration returns the same typed handle; the same
identity/version with another structural fingerprint returns `Conflict`. Opaque code changes are
detected by the required version bump, not by pretending to hash delegate code.

`StartOrGetAsync` binds definition identity, version, structural fingerprint, and fixed-codec input
bytes to the key. Compatible reuse returns `Accepted` with `WasExisting = true`; incompatible
reuse returns the typed conflict and does not start anything. The closed registration/start unions
remain the inspection surface for conflict data and `WasExisting`. `GetHandleOrThrow()` returns the
successful handle or throws `WorkflowDefinitionHostCompatibilityException`,
`WorkflowDefinitionRegistrationConflictException`, or `WorkflowStartIdempotencyConflictException`
carrying the same immutable failure/conflict value; it does not
replace the union. Handle constructors are internal and
abstract result bases are closed to external derivation; constructing a public immutable snapshot
or result variant grants no runtime authority. Query values are fixed-codec detached.
`GetInstanceAsync` reopens a handle only when the instance belongs to that definition and typed
contract; absence and mismatch use `WorkflowInstanceNotFoundException` and
`WorkflowInstanceDefinitionMismatchException` rather than an untyped null.
`GetStateAsync<TState>` returns only the last-committed root state and fails with a typed state-type
mismatch; it never exposes private branch/item or in-flight attempt copies. A correct-type durable
state query whose checkpoint read observed absence raises `WorkflowStateUnavailableException`
when the instance projection exists. The exception carries the instance identity. A missing
projection raises `WorkflowInstanceNotFoundException`. `GetOutputAsync` remains
a nonblocking pending/available/unavailable snapshot query. `WaitForOutputAsync` subscribes
before its first authoritative read, returns detached successful output, and throws
`WorkflowOutputUnavailableException` carrying terminal status/failure when no output can exist.
Ephemeral output waits use notifications without polling. A pending durable output wait uses
local hints and the one-second authoritative recheck under MG-003. Caller cancellation cancels only
the local wait, not the workflow. The start-result extension first calls `GetHandleOrThrow()`, so the
ordinary consumer path is `var output = await start.WaitForOutputAsync(token);`. Resultless handles
have no output member. V1 exposes no workflow-instance enumeration, list/count/statistics, or bulk
retrieval facade; runtime-owned keyed routing and internal continuation processing do not create
such an application API.

Ephemeral accepted-instance queries and starts obey the explicit retained lifetime in MG-054–058.
Host-lifetime retention is the default; a configured policy retires a physically settled terminal
unit, facade/key bindings and all owned payload/router/timer/notification data atomically.
Every ordinary runtime operation on a retired handle or `GetInstanceAsync` for that ID throws existing
`WorkflowInstanceNotFoundException` (`WF-INSTANCE-NOT-FOUND`); old handles never address a
replacement. Already detached values and admitted output-wait results survive retirement.
The issue #16 passive settlement receipt is the sole exception: an already-issued
handle returns its completed proof without lookup, resurrection or a payload pin.
An accepted start/returned handle is not a wait subscription. Under count pressure a completed
job may retire before direct/helper wait admission; not-found then does not mean it never ran,
and replaying the expired key creates a fresh ID (`WasExisting = false`) that may repeat effects.
Size the count above completions within the caller's start-to-observe gap and maintain independent
effect deduplication where needed. Before actual retirement, compatible replay remains existing
and changed intent conflicts; time alone never unbinds a key.

Start-token cancellation observed after runtime creation and before acceptance, or an exception
escaping after `Init`, terminally fences the unaccepted provisional unit through its owning lane
to `Terminated` unless it was already terminal, using caller-independent cleanup authority.
Return the original error, publish no facade/key/handle, protect physical work and clean it
eagerly after settlement outside the accepted budget in both policy modes. Acceptance winning
the election returns `Accepted`; later start-token cancellation does not cancel that workflow.
Internal abort telemetry follows OB-026, not a fictitious application termination command.

The hosting-options declarations in §17.4 and this namespace/assembly table own this policy.
The authoring/builders-only declaration companion has no host-options declarations and is
explicitly excluded from this amendment. The source and executable API/compile/package baselines implement these signatures
together. Independent source approval and fresh package-consumer qualification remain separate gates.

The ordinary `WorkflowInstanceSnapshot` intentionally exposes terminal workflow timeout through
`Status = TimedOut` plus `Failure`, and exposes an active structural wait's optional deadline only
inside `ActiveWaitSnapshot`. It does not expose the in-flight workflow deadline, current
retry-policy attempt coordinate, attempt deadline/outcome, or remaining attempt budget. Those are
advanced runtime diagnostic/telemetry facts, not additional v1 application-management fields;
their absence from this exact snapshot is normative.

Durable ingress compares global `EventId` plus the complete normalized envelope fingerprint before
current route or target state. Identical redelivery returns `Duplicate` even after progression or
terminalization; changed bytes return `Rejected(EventConflict)` without overwriting ownership.
Only `Accepted` and `Duplicate` mean the complete envelope/route intent is durably owned and safe
for upstream acknowledgement. Infrastructure, serialization, and cancellation failures remain
exceptional. A new direct event for an absent or terminal target, an incompatible start binding,
or an atomically unrepresentable fanout snapshot returns the exact rejection and commits no event
ownership or partial target set.

Direct events are stored in the target inbox before a wait exists. Correlation events without one
unique active wait are stored in a route-level inbox keyed by exact definition, contract, and
correlation. Acceptance, wait registration, claim, timeout, cancellation, and consumption serialize
so the oldest eligible accepted event is consumed once or remains pending. No pending-event TTL or
`NoActiveWait` result silently discards ownership. Correlation wait registration remains unique by
`(DefinitionId, WorkflowEventContract, CorrelationId)` and rejects ambiguity before parking.

Definition fanout atomically snapshots all current nonterminal persisted instances for the
`DefinitionId` across versions from provider state, commits independently deduplicated target
deliveries, accepts an empty set, excludes later instances, and reuses membership on redelivery.
Start-or-deliver binds `StartIdempotencyKey` to exact definition/version and normalized workflow
input distinct from event payload, then atomically owns the pending start intent and event. A
callback-only ingress host persists the same ownership/handoff without loading a definition;
definition-owning pumps materialize or rehydrate exact bound work. Post-acceptance semantic failures
become observable poison rather than retroactive broker redelivery.

A contract name, contract version, and correlation ID identify a signal stream. After one wait consumes an event, a later
loop iteration may register the same key and a later-arriving event may satisfy it. OrcaCore does
not claim that an envelope without a wait-occurrence identity can distinguish iterations; authors
that require occurrence-specific matching include that occurrence in `CorrelationId`. Delivery
contains no raw command, fiber, scope, provider-generation, checkpoint, or wait-sequence identity.
Ephemeral hosting provides only process-local descriptor matching and no durable acceptance or
broker-acknowledgement contract. Durable engine or callback-ingress hosting owns
`IWorkflowEventIngress`; mixed ephemeral/durable roles remain rejected.

Each durable `Publish` node records its explicit contract and position in the structural
fingerprint. Runtime-owned replay-stable event, causation, correlation, origin, and occurrence-time
metadata plus fixed-codec payload commit atomically with workflow progression. The external outbox
pump invokes only `IWorkflowEventDispatcher.DispatchAsync(WorkflowOutboundEvent, ...)`. Success
marks dispatch. A retryable failure or adapter exception retains retry below the DU-083 limit.
At the limit the record becomes poison. Cancellation releases the claim and
permanent failure records observable poison. An ambiguous broker send may repeat the same outbound
`EventId`; internal continuation records never reach the application dispatcher. A definition that
contains `Publish` is host-incompatible when no dispatcher is registered.

`Completed`, `Failed`, `TimedOut`, `Cancelled`, and `Terminated` are immutable terminal statuses;
v1 never reopens them. `RequestCancellationAsync` is cooperative and idempotent. `TerminateAsync`
fences progression immediately but applies the same definite-cleanup/quarantine rules as a
deadline; it is not proof that external work stopped. Failed-instance retry is deferred rather
than smuggled in as a terminal-state transition.
Completion, failure, deadline, cancellation, and termination race through one serialized mutation
lane; the first committed terminal status wins and every loser is a no-op/`AlreadyTerminal` result.

### Ephemeral shutdown operation and error boundary (MG-066–069)

Closed refuses new/replayed/conflicting StartOrGetAsync and compatible registration
before fingerprint/codec work, preserving mode/static-compatibility precedence.
Initialization admitted before Closed proceeds normally and may return Accepted;
queued pre-Init starts reject. At Stopping, acceptance wins once or a still-unaccepted
start is fenced with authoritative original error/cancellation priority. No replay
key is expired by closure, and host-stopping never proves the first step had no effect.

| Operation | Closed before Stopping | From Stopping, including Completed | Rejection rationale |
|---|---|---|---|
| Live GetInstanceAsync | Ordinary original-ID lookup | Host-stopping | Can acquire live runtime state/pins |
| Snapshot/state/output query | Ordinary query | Host-stopping, even terminal output | Mapping/decoding can use codecs/dependencies |
| New output wait | Ordinary waiter and pin | Host-stopping | Creates wait/pin/decoding work |
| Cancellation/termination | Ordinary command | Host-stopping | Can dispatch callbacks, lane work or commit |
| Event ingress | Ordinary dispatch | Host-stopping | Can run handlers, resume attempts or commit |
| Initialized/accepted timers/retries/grants | Ordinary progression | No new business admission | Producers must seal before stable zero |
| Passive registered-definition identity lookup | Passive lookup | Passive lookup only | No codec/user/DI/work/commit allowed |
| Detached caller-owned values | Readable | Readable | No engine operation occurs |
| Existing-handle settlement (issue #16; implementation pending) | Passive observation | Passive observation; completed local proof after Completed/correct disposal | No runtime lookup, payload pin, DI or host obligation |
| StopAsync | Enters Stopping | Same operation/cached detached Completed | No new work or TimeProvider use after Completed |

Argument/token and metadata-only original-ID not-found/definition/state mismatch
precedence remain. Already-admitted operations keep normal outcomes and join
obligations across Stopping. After Completed only pure checks, passive registered
identity, detached/cached data and an issued handle's completed settlement receipt
remain; no DI/user work, timers, diagnostics,
notifications or commits. Incomplete reports an obligation count, not identities;
inspect existing stuck-step/state diagnostics before calling stop. The typed stopping
and incomplete exceptions add the two stable codes above with internal constructors.

## Native publishing assessment (approved 2026-10-21)

NF-033 / AC-555–562 have an independently approved native assessment (7639189 /
verdict baae5ad): the ordinary package-only ephemeral journey passes all sixteen
JIT scenarios on Windows Server 2025 x64 and Ubuntu 24.04 LTS x64. Trimmed and
Native AOT builds are AssessedUnsupported with SDK defaults and with the separately
labelled JSON-reflection switch enabled. Exact phase/code/messages, individual
warnings and unavailable unsupported-workload measurements are retained.

No declaration in §17.4 or the authoring companion changes, nor any product API,
compile/package baseline, dependency, friend or fixed-codec/DI ownership rule.
The six default cells and four extras remain separate; these observations apply
only to the tested consumer/package/toolchain profile. Any product compatibility
remediation needs a separate amendment.

## Issue #13 generated metadata contract (source-qualified; release pending)

User-approved corrected checkpoint d8c55f3 / review-only child 25fa36c qualify
this source's bounded public ephemeral recipe. Native run 40762764617 passed
self-contained JIT, full trimming and Native AOT on Windows Server 2025 win-x64
and Ubuntu 24.04 linux-x64. Status: **source-qualified; release pending**.
Released 0.1.0-preview.2 retains its unsupported trimmed/AOT assessment; no new
version is published by this approval. See [the qualified recipe](../ephemeral-native-support.md).

### Exact implemented surface

Namespace/assembly/package OrcaCore. The following declaration is approved for
the implemented source; it is not available in released preview.2. The declaration
companion and executable API/compile/package baselines match checkpoint d8c55f3;
whole-target/source qualification is approved for the bounded recipe only.

```csharp
public static class WorkflowJsonMetadata
{
    public static void Register<TContext>()
        where TContext : System.Text.Json.Serialization.JsonSerializerContext, new();
}
```

One ordinary generated Metadata/Default context covers the finite application
closure. It is process-wide, installed atomically and sealed by first workflow
use (including a failure). A repeated same type is a no-op; other types and late
registration after a legacy seal reject without changing the incumbent. Context
construction/validation failure installs nothing and permits retry before use.
No options/resolver/converter parameter, public reset, new role option/fingerprint,
dependency or friend is added. Provider/scope ownership remains unchanged.

The native recipe is existing AddOrcaCoreEphemeralEngine role registration,
then metadata registration, then author/build, provider construction and existing
typed registry/facade calls. Role setup statically installs Core without DI
resolution/work admission. Existing JIT definition-first usage stays compatible.

### Codec and qualification boundary

orcacore-json-v1 options, product converters, bytes/fingerprints, limits and
common-admitted-shape values remain fixed. Generated mode on .NET 10 rejects
reachable JSON members where AssociatedParameter.IsMemberInitializer=true and
JsonIgnore.Condition is present and not Never. Known closure fails Build/TryBuild
with SFE-TYPE-002 before effects; direct boundaries use NotSupportedException.
The generated shape rule covers omitted and present values. In both modes a
value that passes shape admission must also reconstruct byte-for-byte. Legacy
Reflection rejects an omitted zero that reconstructs as 42. A positional value
state remains eligible regardless of its initializer flag alone. Missing contracts use SFE-TYPE-003 with type/context/remedy. An unused
excluded context root does not invalidate Register.

Baked enum policy and handwritten renamed-property contexts reject before
publication, even with empty converter lists/default options; valid retry is
required. All NS-02a–c/NS-06a–f and original AOT-01–16 assertions remain mandatory.
Native Windows Server 2025 and Ubuntu 24.04 each execute JIT/full-trim/AOT with
SDK-default disabled reflection JSON for trim/AOT. Individual warning accounting,
exact candidate packages and independent qualification gate any support claim.
Durable/DAG/providers/other RIDs and broad compatibility attributes are excluded.
[NF-034, AC-563–574]

### Approved product-converter catalogue amendment (2026-10-25)

In assembly/package OrcaCore, retain namespace OrcaCore.Abstractions.Ids:

```csharp
public sealed class StrongStringValueJsonConverterFactory
    : System.Text.Json.Serialization.JsonConverterFactory
{
    public StrongStringValueJsonConverterFactory();
    public override bool CanConvert(System.Type typeToConvert);
    public override System.Text.Json.Serialization.JsonConverter CreateConverter(
        System.Type typeToConvert, System.Text.Json.JsonSerializerOptions options);
}
```

Only the existing class accessibility changes. Its eleven-type switch, converter
bodies and strong-value attributes remain fixed. Ordinary generated DTOs may use
the product attribution; explicit context converter settings remain prohibited,
even when listing this factory. Construction/conversion has no metadata seal,
registration or DI/host effects. NS-02d/NS-06g–h supplement the existing cases;
API/compile/package coverage and all six native cells include NS-02d/NS-06g–h.
This adds no compatibility claim for other engines or released preview.2.

### Approved throttle metadata annotation (2026-10-26)

The existing StepExecutionThrottle.For<TStep> declaration above carries only the
Interfaces metadata requirement on TStep. Validation body/order, exact named-step
identity, errors and physical ownership remain unchanged. Annotated generic
wrappers propagate the same requirement. NS-09a covers valid/inherited steps,
invalid types and capacity-first validation in JIT, trim and AOT with no IL2090.
This is method-scoped catalogue approval, included in all six approved native
cells; no broader API or engine is qualified. The authoring declaration companion does
not declare this hosting value type; its authoring surface remains unchanged.

### Approved 2026-10-27 public-consumer boundary

NS-10 follows the bounded public recipe approved in the adjacent amendment:
typed inbound value construction/materialization, typed StepResult.WaitForEvent
parking and physical cancellation/join, timers/retries, transient-pool grants,
root Parallel and bounded ForEach. The public ephemeral closure exports neither
live event ingress/resumption nor outgoing Publish. These receive no native
credit. Existing internal event regressions remain required, without substituting
for public-package execution. NS-07/08/11 prove public value rejection and
retained-instance state; they make no public delivery claim. Every original
AOT-01 through AOT-16 assertion, NS group and mandatory subcase remains required.
A future ingress/publish capability requires its own reviewed public contract.
This is an explicit qualification-scope adjustment, not the old full event
requirement passing. Source/public API and the fixed codec are unchanged.

## Issue #16 exact application amendment (contract approved; implementation pending)

The new getter in §17.2.4 and nonvirtual base method in §17.7 are normative
declarations, **not implemented or released APIs** in preview.3. The resultful
handle inherits settlement unchanged. Both belong to PackageId/assembly and
namespace OrcaCore; no public constructor/setter, helper, overload, option,
exception class, package, provider port, dependency or friend is added.
The declaration companion changes in this canonical transition; executable
assembly API/compile/package baselines remain unchanged until source task 3.

CR-014/014a/016, MG-070/071, CP-033, PR-042, NF-035 and AC-619–638 specify the
full behavior. Both ephemeral output waits expose an elected single business-step
original through inherited InnerException, without changing the wrapper's public
shape. Failure remains detached/authoritative with nullable diagnostic ExceptionType;
Code remains identity. Runtime-created failure provenance is not removed by the
constructor summary above. Retry identity, user-thrown invocation wrappers,
aggregate/no-live-inner, recovery, late losers and retirement ownership are exact.
Multiple observers can share the original; use ExceptionDispatchInfo or wrapping,
not `throw inner;` that resets its stack. Durable originals/type production stay
unchanged; actual stored failure bytes must match base 0a8e375.

The fixed codec retains five-field null-type nodes and exact seven-field typed
version-2 nodes (version, code, message, authoredLocation, occurrence, exceptionType,
causes). New readers accept mixed graphs; malformed/duplicate/version/type/provenance
input rejects. All-null-type graphs keep exact old bytes. Occurrence remains v1
and codec ID remains orcacore-json-v1 by the approved subformat amendment. Old
binaries reject typed data; use a matched new package closure. No type resolution,
live exception serialization or converter hook is permitted.

| Existing handle settlement call | Required outcome |
|---|---|
| Pre-cancelled token, either mode | Local OperationCanceledException before mode/proof checks |
| Durable, valid token | NotSupportedException without DI/provider I/O |
| Ephemeral nonterminal or physical work pending | Passive subscribe/recheck wait, no polling/pin/host lease |
| Closed or Stopping | Same passive observer; ordinary new live operations retain their rejection rules |
| Retired old ID / expired key | Original completed receipt; no lookup/resurrection/tombstone or replacement access |
| Completed and correct owner disposal | Cached local proof only; no DI/codec/user/timer/diagnostic/commit work |

Settlement requires terminality plus final physical handoffs and sealed admission,
not a replaceable WhenSettled epoch, query-pin release or retirement-cleanup success.
Local cancellation affects only one observer. No-handle provisional aborts have
no public receipt; external/step ownership or completed host join remains necessary.
Per-instance success does not authorize root DI disposal or join fire-and-forget
child processes. The new source must retain every issue #13 native journey and
prove type-name parity in all six cells before claiming new qualification.

## Workflow position-fact protocol addition

The advanced `OrcaCore.Runtime.Protocol` assembly admits this exact additional declaration:

```csharp
namespace OrcaCore.Abstractions.Durable;
public sealed record WorkflowExecutionPositionChangedEvent : WorkflowEvent;
```

It adds no payload members beyond inherited `WorkflowEvent` identity, instance, command, causation, occurrence-time and optional `ParentInstanceId`/`RootInstanceId` lineage fields. The fixed codec discriminator is `WorkflowExecutionPositionChangedEvent`, the twenty-second workflow mapping. The prior 21 workflow mappings and `orcacore-json-v1` bytes and the separate DAG framing remain unchanged. Yield/fiber-failure checkpoint commits include this fact as an optimistic concurrency fence; the fact does not contain or reconstruct the replacement envelope. Providers use the existing atomic expected-version append contract. This is an advanced provider/custom-host record, not an application authoring node or public repair operation. Matched binaries and fresh/reset stores are required for this greenfield addition.

## E06 ephemeral continuation ownership amendment (2026-11-27)

The reviewed E06 amendment preserves resumed causation already required by
`workflow-contracts`. EventEnvelope gains exactly one get-only nullable property
and one internal cause-carrying constructor; its original internal constructor
remains available and supplies null. No public constructor, setter or ephemeral
live ingress is introduced. Shared-package compatibility does not qualify the
existing durable pending-resume timestamp/cause projection; that is next-area work.

The ephemeral continuation contract SHALL preserve exact optional metadata,
compensate only registrations created by a discarded precommit timer turn, retain
unaffected owners, and never replay admitted attempt authority or committed
child/merge/event/timeout progress after a later structural fault. A committed
wait timeout SHALL keep its event arm consumed and release its exact
reservation once on unwind. Internal manual dispatch SHALL respect pre-delegate
caller cancellation while accepted callback execution belongs to the instance/host;
completed timers stay discharged and unprocessed batch claims remain claimable.
Existing bare Delay/selector precommit failures remain retryable.

The amendment, exact predecessor/successor edits, eight post-gate stages and
independent verdict are owned by `repair-ephemeral-continuation-commit-boundaries`.
Finite proof and current compiled evidence are recorded under E06; they add no
unbounded, durable or native-support claim.

## Ownership amendment to the selected-mode matrix

Both modes require CR-030 and CR-040–044. Ephemeral authority is local. Durable requires
DU-022/060, including recovery and callback-only deployments. The public authoring
declaration and package topology are unchanged. Internal grant, receipt and claim handles
never reach authored code. Legacy advanced unfenced timer operations fail explicitly on
the new schema (document 10). This is a behavioral compatibility break for consumers
using those ports. Use fenced hosting after draining the old deployment.

Execution locality follows DU-085 and DR-083–084. The unit of Durable placement is the instance. Separate DAG children MAY run simultaneously on different eligible hosts. Local Parallel and ForEach SHALL retain cooperative scheduling and existing ordering. No new application message kind, configuration or host-affinity promise is introduced.

## Versioned contract, capability and typed subscription amendment

This is the normative target for the three changes. Product implementation and release qualification remain pending. These additions amend earlier exact inventories in this document. All unspecified exclusions and type-placement rules remain in force.

### Trusted registration

The four mapping overloads in §17.5 belong to OrcaCore.Durable.Hosting. Capture immutable verified declarations per service provider before serving requests. The non-generic overload accepts only a no-payload descriptor. Use the generic overload for typed wire contracts. Equal mappings are idempotent. Reject null, incompatible duplicate, missing metadata and invalid direction at composition or startup before exposing capabilities. Bare dispatcher presence is insufficient. An engine can dispatch with no registered workflows when an exact writer and dispatcher are installed. Callback-only ingress installs readers but no writer, workflow registry or pump.

Static typed workflow receivers also establish trusted local readers. Explicit reader registration covers external callback endpoints, signal-only traffic, cold dynamic readers and pre-definition arrival. Trusted dynamic selection can bind at wait registration. A durable Publish requires a declared writer mapping and dispatcher, otherwise return the existing MissingWorkflowEventDispatcher incompatibility. Never infer a mapping from incoming content. Missing mappings for new ingress fail with NotSupportedException before ownership after checking existing identity. Invalid payloads use the fixed-codec exceptions. The EV-012 rejection set is unchanged. A Rebus or other application adapter preserves stable IDs and original causal, correlation and occurrence metadata across retries and acknowledges only Accepted or Duplicate. No broker SDK enters a product package.

### Typed interest and occurrence

`WorkflowSubscription<T>` belongs to OrcaCore and is declared in the authoring companion. For starts an immutable nonempty list with an ordinal name. Or returns a new declaration. Each member is a concrete typed payload assignable to the family. Declaration equivalence requires exact family proof, name and complete concrete member bindings including nominal proofs, independent of list order. The closure must be available under generated metadata. Never discover members by scanning assemblies. Reject null arguments eagerly. Duplicate members, duplicate names, overlapping concrete declarations, undeclared waits, unused declarations and invalid placement fail Build/TryBuild with SFE-AUTH-CAP-001 at the offending path. Retain specific codec diagnostics.

In both engines the two Subscribe overloads are root-only, consecutive after Init and before the first executable instruction. The two Wait overloads on the same declaration are legal on sequential roots and root-nested If/While bodies using the ordinary nested builder. No branch, item, lease, dynamic or DAG subscription surface is added. Existing Wait and Publish descriptor calls remain. Optional subscription filter is one exact resolved correlation. Without a filter the family accepts all correlations. A zero or negative timeout is invalid. No wildcard, opaque predicate or implicit interruption.

`EventEnvelope.GetPayload<T>(WorkflowSubscription<T>)` requires the exact matched declaration. Decode with the captured concrete descriptor and then expose the detached value as T. A different declaration, incompatible nominal member or ordinary wait fails with ArgumentException before decode. A signal-only wait retains DR-063 denial. Keep the exact descriptor overload for the authorized concrete member. The active snapshot changes under MG-080. No raw provider token or nominal proof is public.

Ephemeral retains at most 4096 unresolved shared route receipts per host. Check duplicates first and refuse new unique admissions at capacity before publication. Never evict a receipt while any delivery remains unresolved. On final consumption or terminal disposition immediately free this slot, independent of workflow lifetime. Retain the last 4096 settled receipts in completion order, including empty sets. Evict a settled receipt and its associated per-target deduplication keys atomically under the routing gate. A retry after eviction is a new local admission and can select different targets. Preserve existing exact-route retirement. Process exit loses local interest, receipts and pending deliveries. An internal local event may use the Subscriptions routing rule. Durable acceptance, public ingress and workflow Publish remain Durable-only.

## Protected effect integration boundary

The protected-disposition protocol is a breaking Durable deployment change. An engine-only synchronous protected path needs no new registration. Register external lifetimes under DR-082, including create-or-observe calls that return successfully before the external job stops. A pure wait needs no such registration. After entry, an unclassified failure can quarantine tickets even when application code knows it rejected before submission. Migrate integrations requiring automatic clean failure or retry to a newly versioned definition with a trusted DR-082 evidence source. An absent required source defers execution. A configured source that cannot establish a disposition yields uncertainty. Neither situation permits an optimistic fallback.

Only trusted Durable hosting may register or query a source. Provide the integration an opaque correlation without exposing provider authority, grant handles or raw dispatch credentials to authored code. Keep the existing public step result, DSL, control and stop-confirmation contracts. No evidence supplied through workflow state, event payloads, ordinary handles, exceptions or caller flags is trusted. No new public signature, package export, dependency on a particular database SDK or automatic trust in an integration is authorized here. A new public adapter surface would require separate review before use. Preserve Ephemeral behavior.

## Ordinary execution resources

The [admission contract](../../openspec/changes/add-shared-execution-resource-limits/artifacts/stage-23-contract.md#public-contract) defines the name, exact-type attribute, catalog, bounded policy interface and diagnostics. Both roles expose an empty-by-default ExecutionResources catalog. On the eight non-leased builders UsingResource may decorate a named step once, in either order with timeout or retry. Identical defaults coalesce. Legacy throttle conflicts fail preflight. After mode, dispatcher and pool checks, return HostIncompatible with a sorted immutable ExecutionResources failure before fingerprint comparison. Reject unsupported provider protocols before mutation.
