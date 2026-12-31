## Context

A database team wants at most four jobs writing orders across all hosts. Several definitions use different step types. The precise unit Orca controls is admission to a physical step body. The database still owns its sessions, locks and transaction results. A slot can cover several SQL statements or none.

[Existing transient governance](../add-runtime-concurrency-limits/proposal.md) covers exact-type throttles and Ephemeral pools. [Protected execution](../define-protected-execution-lifecycle/proposal.md) retains a lexical obligation across retries until it has evidence to release safely. [Single-owner execution](../serialize-workflow-instance-execution/proposal.md) already records physical dispatch identity and activity. [Continuation scheduling](../unify-durable-continuation-scheduling/proposal.md) already supplies worker budgets, advisory wakes and independent recovery. Extend these last two mechanisms for ordinary dispatches.

## Goals / Non-Goals

- Let an application declare one ordinary resource per named step. Put operational limits on the host. Preserve single-writer workflow decisions, cancellation, retry accounting and deterministic recovery.
- Protect a shared dependency without requiring application lease management, peer discovery, a leader, provider-specific adapters or a second renewal service.
- Leave lexical protection and all current opt-out paths intact. Exclude call-level interception, multi-resource bundles, live resizing, pre-dispatch forecasting, exact transaction counts and physical connection affinity. See the two future proposals.

## Decisions

### 1. Separate declaration, configuration and ownership

| Owner | Responsibility | Lifetime |
|---|---|---|
| Workflow definition | Resource key and optional workload class at a named step | Fingerprinted definition version |
| Host | Frozen catalog, local capacity and policy implementation | Engine host lifetime |
| Durable provider | Authoritative distributed policy identity, counters, start history, wait order and dispatch links | Store incarnation and partition |
| Fiber occurrence | Exact pending request, including branch or item | Until admitted or removed |
| Physical invocation | One grant tied to its unique dispatch ID | Through return or eligible distributed reclamation |
| Worker | Execute one admitted body and report activity and return | No reusable quota ownership |

A decorator on the immediately preceding named step and a default on its exact step type compile to the same descriptor. Identical A+B declarations coalesce. Reject duplicate decorators, disagreements, unknown classes, invalid placement, aliases and stacking with transient pools or protected scopes. Reject a new ordinary binding on an exact type that also has a configured legacy step throttle in v1, avoiding ordered multi-acquire. Existing definitions using only legacy limits continue unchanged. No implicit matching by base type or constructor inspection. Use a trim-safe descriptor path for the supported Native AOT surface.

#### Proposed v1 surface

Use `ExecutionResourceName.Create(string)` for an ordinal, case-sensitive key. A uses `UsingResource(ExecutionResourceName resource, string? workloadClass = null)` immediately after a named step and preserves its fluent policy surface. B uses `[UsesResource("orders-db")]` or `[UsesResource("orders-db", "slow")]` once on the concrete class. Use the identical key validator for attribute literals. Read the exact named step's metadata during definition construction, including the supported trimmed path. No assembly scan. Reject blank keys and explicitly empty classes. The [examples](artifacts/examples.md) use one immutable descriptor for either declaration.

Both roles accept an optional `ExecutionResources` catalog built with `ExecutionResourceCatalog.Create(resources => ...)`. An absent catalog is empty. Each `For(key)` selects one scope through `OnThisHost()` or `Distributed()`. It offers `MaxConcurrent(int)`, either `MaxStarts(int, TimeSpan)` or `MaxStartsPerLane(int, TimeSpan)`, and `ForClass(string).MaxConcurrent(int)`. No ordinary policy requires creating a protected pool. Keep the existing Durable partition setting. Validate and freeze the catalog at options registration. Reject invalid ranges, empty policies and conflicting duplicate profiles immediately.

#### Compatibility and installation

[§17](../../../docs/specs/17-selected-mode-capability-matrix.md) currently closes the registration and compatibility hierarchies. Propose **one new failure payload** `DefinitionHostCompatibilityFailure.ExecutionResources(IReadOnlyList<ExecutionResourceIssue> Issues)` inside the existing `HostIncompatible` result. Each issue contains the key, optional class and stable reason (missing key, unknown class, unsupported scope or provider, incompatible profile, or legacy throttle conflict). Sort and deduplicate by ordinal key, class and reason. Return an immutable copy. Preserve mode mismatch first, then existing dispatcher and pool checks where applicable, then ordinary compatibility, then identity and fingerprint comparison. `GetHandleOrThrow()` retains its existing exception mapping. A rejected dynamic registration leaves installed handles usable. Stage the entire startup batch before writes, installation or loops. Test both registration paths and exhaustive consumers when amending §17.

Persist scope and required capabilities for Durable selection. Bind by store incarnation, governance partition and ordinary key. Workers must agree on scope, defined classes, enabled constraints, rate mode and windows, and custom policy ID, version and configuration. Distributed ceilings and logical lane identities also agree. Local numerical limits and local lane numbering belong to each host. A process cannot reset distributed history by changing policy revision. Refuse incompatible participation before claiming work. Require a reviewed migration to alter a persisted profile.

### 2. Count permission to enter

Host-local state uses a host-scoped coordinator, monotonic time and no cross-host counters. Ephemeral has no distributed option. Rehydrate Durable local waits by exact occurrence on a compatible host. A fresh process starts with a fresh local budget, including rate history. It can execute eligible work even when another host's local pool is full. Never copy an in-process grant to another host.

A distributed resource is keyed by store incarnation, governance partition and ordinary resource name. Use a separate namespace and records from the protected lease aggregate. InMemory can model a single shared store for tests. Production target is PostgreSQL. Keep SQL Server experimental until its own evidence passes. Refuse unsupported configurations before mutation.

Apply enabled constraints conjunctively. A shared ceiling of four with a slow ceiling of two permits two slow plus two regular, or four regular. Two independent keys with ceilings two and four allow six. A rolling window of ten starts over one minute counts timestamps in (now − one minute, now]. Ten simultaneous starts are valid. At exactly one minute the oldest charge expires. One total window spans all classes and lanes. A per-lane window uses stable logical lane numbers 1..N, one active dispatch per lane, independent of process and connection pooling. Require a fixed concurrency N for lanes. Use one rate scope per resource. Choose the oldest eligible request, then a free eligible lane by stable rotation. Combine limits without partial debit. Store at most the live charges allowed by each window plus separately retained replay evidence.

A start is spent once when physical dispatch is durably authorized, even if the worker dies before calling user code. This conservative charge prevents overselling after a lost reply. An actual new dispatch including a retry or valid redispatch spends again. Re-reading a decision, a denied request, selection, reservation or notification spends nothing. Return, failure, cancellation after admission and expiry do not refund starts. A quota on admissions cannot promise a precise SQL commit rate.

### 3. Close the reservation gap

The following lifecycle applies to one ordinary distributed request. Every path back to selection rechecks current authority.

```mermaid
flowchart TD
    Ready[Eligible step occurrence] --> Decide{Provider decision}
    Decide -->|Denied| Wait[Commit exact wait and yield visit]
    Wait -->|Signal, timer or discovery| Ready
    Wait -->|Cancellation wins| Removed[Remove waiter and wake successor]
    Decide -->|Granted| Grant[Commit dispatch, grant and start charge together]
    Grant -->|Confirmed and current| Run[Enter body once]
    Grant -->|Reply lost| Resolve[Reconcile exact decision before retry]
    Resolve -->|No commit| Ready
    Resolve -->|Committed but unused| Check
    Run -->|Physical return| Release[Release exact grant and mark due work]
    Run -->|Activity check due| Check{Authoritative grant still valid?}
    Check -->|Yes| Recheck[Schedule next check]
    Recheck --> Check
    Check -->|Evidence unavailable| Repair[Diagnose and retry check]
    Repair --> Check
    Check -->|Expired or returned| Release
    Release --> Signal[After commit signal the scheduler]
```

The [current driver](../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.cs) commits an attempt and its deadline before [entry confirmation](../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.Helpers.cs) calls `DurableInstanceOwner.BeginAsync`. The latter opens a separate authority update. An ordinary limit inserted there would charge timeout while waiting. For bound steps branch before that attempt checkpoint. Prepare the possible outcomes, then let one provider transaction choose the outcome and perform the matching append and `InstanceAuthority.Admit` transition. Preserve the existing unbound and protected paths. A scheduler budget ending before this decision leaves the request eligible without a debit.

1. Identify the logical request by partition, instance, generation, fiber occurrence, instruction/iteration, operation, attempt and resource. Give every physical entry a fresh dispatch ID. Bind decisions to expected stream/checkpoint version, owner epoch, store and policy revision. An ambiguous request repeats the same idempotency key until reconciled.
2. Follow the [keyed provider integration plan](artifacts/provider-integration.md). Pin store identity first. Discover dependencies and acquire ordered reservations including the ordinary resource key before instance authority. Revalidate membership under exclusion. A changed dependency before mutation can restart within the original budget. An uncertain commit requires reconciliation. No external calls or application callbacks inside locks. Sample provider time after exclusion and advance the existing time floor for resource decisions. Check current control, deadline, worker eligibility and turn budget.
3. If denied, atomically persist the blocked occurrence, queue order, failure-free delivery disposition and next durable wake. Commit before surrendering the last continuation. A fresh attempt has no running step clock yet. Retain a previous in-flight ordinal and absolute deadline on uncertain redispatch. A due workflow deadline always wins.
4. If eligible, atomically remove the wait, record dispatch authority, attempt coordinate and deadline, spend rate and create any concurrency permit. A failed condition commits none of those effects. Only a fresh confirmed grant can enter. Reconcile lost acknowledgements against the decision journal. Never invoke twice from a replayed result. A replacement fences the old owner and follows normal redispatch rules. Recheck control and validity before author entry after any suspension. No database transaction spans user code.
5. For Durable host-local use one tentative local reservation during the conditional dispatch write. Abort it on definite rejection. Reconcile uncertainty without holding a worker visit or admitting another copy. A denied local check registers a versioned waiter under the local lock and commits the durable intent. Recheck the version on publication so a concurrent release cannot be lost. Restart relies on the durable intent. No local slots survive restart.

A process can pause after its final check. Atomic authorization protects the store's quotas. It cannot atomically control external systems. Side effects still need idempotency or resource-side fencing.

### 4. Link expiry to the physical dispatch

Reuse activity recorded by `DurableInstanceOwner.WatchAsync` and `InstanceAuthority.ObserveActivity`. The current 30-second activity window and one-second observation cadence are implementation inputs, not new public tuning options. Host liveness says little about a single attempt. Workflow ownership can change before a body returns.

Cache the next check time on the permit. On contention or recovery at that time, serialize against the exact dispatch's activity and return. Refresh a stale cache if the dispatch is still valid. Otherwise reclaim once on proven expiry or return, clear capacity, and wake eligible work. Renewal cannot revive an expired dispatch. A late return can record history but cannot decrement a replacement. Keep dispatch evidence through the last linked decision and prune only after all dependents are reconciled. Missing, corrupt or mismatched evidence blocks affected admission with diagnostics and retry. Never parse a provider's private JSON from the engine.

A physical return releases ordinary capacity even on exceptions. Do so before retry backoff. A cancellation request initiates stopping. It is insufficient to freeze renewal or release capacity. A running local body retains capacity until actual return. Report age and overdue work.

**Agreed recovery rule for ordinary distributed work.** Freeze the horizon only in the transition that permanently rejects publication from that exact dispatch, such as a committed timeout decision, irreversible branch retirement or elected stop. Record the last valid activity deadline atomically with that fence. Never extend the frozen value, even if [physical monitoring](../../../src/OrcaCore.Engine.Durable/Execution/DurableInstanceOwner.cs) continues for other safety protocols. Honor earlier return. After that horizon reclamation can overlap an uncooperative body. It never applies to protected obligations. Without a deadline or irreversible stop a responsive hung operation can renew indefinitely. The provider experiment exercises the rule. Engine qualification is still required.

On lost connectivity stop authorizing new distributed work, request cancellation on renewal uncertainty, and suppress stale publication. Other hosts act only through the authoritative store. A disconnected worker cannot switch to local capacity. Repeated failures may accumulate physical overlap even if valid permits stay within bounds. Record suspected residual work separately and document downstream circuit breaking, idempotency and reconciliation. Fixed expiry caused healthy overlap and a dedicated heartbeat duplicated writes, so neither is a v1 selector.

### 5. Make waiting a scheduling state

An unavailable step records one waiter per occurrence. Release the execution path, instance turn and continuation worker immediately after commit. Keep admitted ForEach items and started DAG children counted by their own ceilings. Run an eligible sibling. Exclude already parked occurrences from normal resubmission. This is sufficient for v1 even if an initial visit discovers a full resource.

Use increasing queue sequence and oldest **eligible** admission under the relevant coordinator. A class at its ceiling cannot obstruct another class. A fresh arrival cannot bypass an older eligible waiter. A bounded scan persists its cursor or maintains per-class heads so a long ineligible prefix cannot hide eligible work. Skip workers missing required capabilities without consuming queue priority. Local fairness is per host's competing local requests. A replacement host re-evaluates durable intent on its own coordinator.

Release, expiry, rate eligibility, cancellation of a predecessor and policy recovery mark a bounded candidate set due. A due mark conveys no grant. Recheck under exclusion. If the page ends before the oldest eligible candidate can be determined, save the next cursor and schedule another page. Never let a new arrival jump an unexamined older page. Pin a high-water sequence for the pass. Tail insertion alone cannot reset the cursor. Revalidate earlier candidates affected by a change in eligibility, including a policy that depends on new demand.

1. In the release transaction update the exact grant, resource revision and durable due index. Retain the earliest timed check for rate windows, activity expiry, policy review, workflow deadlines and existing attempt deadlines. Index by partition and due time for discovery, and by resource, class and queue sequence for ordered service.
2. After commit signal the existing local scheduler without blocking, coalesce duplicate signals and prompt the resource selector alongside normal discovery. For timed eligibility, arm the scheduler's next wake from the earliest due instant even when no release is expected. Use the host coordinator's own notification for local release. A local wake racing durable registration uses the revision check in decision 3.
3. A compatible worker rechecks exact occurrences under normal visit budgets. If the signal arrives before registration or the worker dies after discovery, committed state remains discoverable. Independent bounded periodic scans cover missed signals, other hosts and restarts. Within a live scheduler the signal must avoid waiting for the next periodic scan. A different host may have to wait for discovery. No poll loop per waiter or peer network is required.

Cancellation, termination, branch loss, generation changes and deadlines invalidate the exact request before fiber removal. If admission won first apply active-body rules. Make teardown idempotent, invalidate stale wakes, repair orphan indexes by reconciling checkpoint and terminal state, and wake the next eligible waiter. Host drain stops new dispatches and preserves unresolved Durable obligations. Keep accepted starts observable through handles. A capacity delay never consumes failure thresholds or retry attempts.

### 6. Keep advanced policy code outside authority

Register a versioned deterministic policy on a resource with `WithPolicy(string id, int version, string configurationDigest, IAdmissionPolicy policy)`. The host supplies an immutable instance and the same configuration digest across participants. The proposed extension has one synchronous method.

```csharp
public interface IAdmissionPolicy
{
    AdmissionDecision Evaluate(AdmissionSnapshot snapshot);
}
```

The snapshot contains the resource, candidate class and wait age, optional free slot count, bounded demand by configured class, decision time and revision. Use coordinator time for local profiles and store time for distributed profiles. Decisions are `Eligible(validFor)`, `DeferFor(delay)` or `WaitForChange(change, reviewAfter)` where change identifies capacity or demand on this resource. Durations must be positive and finite. Anchor them to the sampled time. A waiter must be reconsidered by its review time even when the expected change never happens.

A policy can only narrow built-in permission. Evaluate outside provider and local coordinator locks, then recheck the decision's lifetime, demand revision and all hard limits under exclusion. Recompute on stale input. Reject unbounded, invalid or conflicting output. A fault produces an observable recoverable policy error with bounded retry, no grants, quota charges or business retries. No custom database writes, lease evidence, release authority or arbitrary code inside a transaction. The [examples](artifacts/examples.md) separate this interface from existing protected evidence readers.

#### Durable host-local eligibility can expire during confirmation

A custom policy may return `Eligible(validFor)` before the provider confirms a dispatch. Check the decision again immediately before entry using the original host's monotonic clock. The validity interval excludes its end. A late reply cannot extend it.

If the provider confirms a committed authorization at or after that boundary, account for the start exactly once. Retain the full local rate window from observed confirmation. Skip the body, retire that exact unentered dispatch and release its concurrency slot. Replaying the confirmation cannot enter the step, charge again or restart the window. Keep the original attempt deadline. If the attempt is still runnable, a fresh dispatch requires a new policy evaluation and all built-in limits must permit it.

For example, a decision valid for 100 ms can expire while a database commit takes 120 ms. The first authorization consumes one start and produces zero calls to the repository. With a one-start-per-minute limit, a second authorization must wait for the local window to clear. A definite rejection consumes no start. An unknown commit keeps its tentative reservation until reconciliation.

## Risks / Trade-offs

- A hot key serializes small decisions. Bound scans and histories, index due time and compare provider overhead with and without local notifications.
- Clock rollback delays progress. Use provider time under locks, a monotonic floor and clock anomaly telemetry. A large forward jump can expire work early. Include clock-fault drills.
- A stuck step can continue to affect a dependency after expiry. Use protected execution where overlap is unacceptable. Never relabel #77 quarantine as an ordinary timeout.
- The prototype had one waiter per workflow, allowed barging and left cleanup gaps. The [qualification plan](artifacts/qualification.md) treats all three as blocking correctness work.

## Migration Plan

Approve numbered and capability changes before implementation. Add a distinct versioned schema and provider capability. Start with empty opt-in catalogs and preserve old fingerprints. Verify store/worker compatibility before enabling new versions. Roll forward with compatible workers first. To roll back, stop new admissions, drain or reconcile active work, retain deduplication and rate history through their required horizons, then remove bindings only for new definition versions. Keep a compatible reader while any new-format work remains. Never roll back by deleting permits or clearing protected records.

## Stage 2.2 review disposition

Retain both declarations, local and distributed limits, execution-linked renewal and mandatory parking. The coordinator counts authorized starts, including retries. It cannot enforce a precise SQL transaction or connection limit. Choose split steps when only the save needs capacity. C and predictive selection remain separately owned. Keep the [Stage 1 negative control](../../../tests/OrcaCore.Integration.Tests/RealWorld/ProtectedTransactionTests.Quarantine.cs) in every qualification run.

The design review found a split attempt/dispatch transaction, live physical observations after stop, and a risk of locking unrelated cold keys. Decisions 3–5 and the [provider handoff](artifacts/provider-integration.md) specify the required changes and tests. Before source work, review the new compatibility payload, exact protocol and lock-order contract, freeze the provider measurement budgets, and synchronize only approved requirements. This review grants no implementation or release approval.

## Stage 2.3 contract clarification

The [contract review](artifacts/stage-23-contract.md) resolves class declaration, local uncertainty, policy expiry and scope of activation. It takes precedence over the earlier sketches for those details.
