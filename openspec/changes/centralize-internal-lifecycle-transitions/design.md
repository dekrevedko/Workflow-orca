## Context

[Proposal](proposal.md) · [Source inventory and example decisions](artifacts/decisions.md) · [Proposed contracts](artifacts/contracts.md)

The workflow, a capacity obligation and a delivery attempt can have different lifetimes. A terminal workflow may still need a release published. An expired dispatcher may return after another host has reclaimed the record. A single workflow status cannot answer either question.

The local baseline is `codex/lease-confirmation-outcomes` at `5aa87e41`. Its [confirmation policy](../../../src/OrcaCore.Engine.Durable/Driver/LeaseConfirmationTransitions.cs) already describes six permitted publication edges. It is a useful reference for checking a transition without doing I/O. Its attempt state is distinct from the persisted obligation. This proposal does not assume that branch is merged.

The branch now includes master `1f3014f2`. See [what changed for this design](artifacts/combined-openspec-provenance-2026-12-31.md#effect-on-this-change) before starting a migration slice.

## Goals / Non-Goals

Make “is this transition allowed, and what follows?” answerable without mutation. Eliminate duplicated decisions at the selected boundaries. Preserve public results, error precedence, telemetry, wire values, transactions, clock sampling, dispatch counts, data recovery and each engine's guarantees. Keep the implementation small enough to audit.

The initial scope covers workflow command eligibility, reconciliation of protected obligations and settlement of claimed outbox attempts. Retain existing lifecycle owners for scheduler fairness, event subscriptions, retries, worker supervision, claim selection, dead-letter administration and DAG replay. Do not convert projections, arbitrary status assignments or all enums into state machines.

## Decisions

### Compare three implementations before migration

Run these trials in disposable builds after the contract checkpoint and before changing production paths. Pin the baseline revision, package hashes, .NET SDK, OS, CPU and provider versions. Use the unchanged implementation as a control. Keep one independent [expectation matrix](artifacts/decisions.md) for every candidate. Report each candidate even when it fails early.

| Candidate | What to build | What would rule it out |
|---|---|---|
| A. Stateless directly | Use [Stateless 5.21.0](https://www.nuget.org/packages/Stateless/5.21.0) through its public API. Configure the real lifecycle edges and query the current state with typed inputs. | If the public API cannot provide the selected action and typed reason without mutating authoritative state or repeating rule selection, document the smallest failing case. Count any custom translation beyond calling the API under B. |
| B. Stateless with a thin adapter | Pin the same package. Let Stateless select the rule once. Translate its result to OrcaCore's typed decision. If needed evaluate an isolated temporary value with no effects, discarding it on every exit. | Reject an adapter that duplicates guards, adds another transition table or matching algorithm, parses exception text, relies on private APIs or leaks state between callers. Include construction and reset costs. |
| C. Internal immutable evaluator | Implement only the generic lookup, exclusive guard matching, typed outcomes and inspection sketched below. Reuse it across all three lifecycle examples. | Reject domain-specific matching code in the evaluator, additional rule sources or changes to existing authority boundaries. Charge all maintenance and packaging costs to C. |

**What the initial probe established.** A small local test with 5.21.0 observed `CanFire` returning true for both a permitted change and an ignored duplicate. An injected entry failure after the external setter left the new value in place. Reproduce both as controls. The [library's transition sequence](https://github.com/dotnet-state-machine/stateless#transition-order-and-exceptions) explains why business effects must stay outside the machine. The probe's analyzer build did not publish a Native AOT application. It establishes no candidate ranking.

#### Same decisions and failure schedules

- Exercise Core's nine statuses by ten triggers and all 32 election inputs. Include equal deadlines, an already elected final outcome, a blocked fiber with a runnable sibling, a duplicate request and a late terminal signal. Compare the Ephemeral mutation and Durable committed event or empty decision.
- Cover all 24 confirmation publication pairs plus active ticket loss, missing and foreign evidence, accepted release with a busy owner and recovery after takeover. Preserve the original winner and successor tickets.
- Compare mark, release and poison with stale or current attempt, entry proof, expiry during a lock wait, clock rollback and claim replacement. Run InMemory against a surviving store and both databases with independent restart processes. Preserve post-lock checks and settlement bookkeeping. On ordinary and typed event rows probe `MarkAsync(Claimed)`, `MarkAsync(Pending)` and an undefined state value in addition to the normal settlement targets. Record each provider's result, exception and persisted row. A typed identity requires the existing entry evidence. The general mark implementations can accept targets outside the normal pump path. If the observed contract and the proposed rejection or self-transition policy disagree, preserve a minimal reproducer and withhold that migration for separate resolution. A prototype cannot silently tighten the public store contract.
- Inject an extra matching guard, reverse declaration order, invalidate authority after the query and lose a commit response. Require a named check to detect each deliberately wrong decision. Compare the exact disposition, target if any, reason, public result, observable effects, persisted bytes and recovered state. Run one implementation per isolated fixture. Never issue a business effect twice to compare outputs.

A correctness mismatch disqualifies that candidate until resolved. A missing test is inconclusive. Record the failing input and any skipped later measurements explicitly. Do not reinterpret a handled trigger as permission to change state.

#### Cost and portability

Use the same Release harness, fixed input mix and deterministic seeds. Predeclare tolerances for throughput, p95 decision time, allocation and retained memory before candidate measurements. Measure cold construction separately from repeated decisions. Run warmups and at least five paired samples per cell, alternating order. Measure one active instance and 10,000 independent instances with one and eight workers. Serialize each instance and never share a mutable machine across workers. Include configuration, temporary machines, contention and adapter overhead. Report raw timings, decisions per second, bytes allocated per decision, retained bytes per resident instance and provider calls separately from end-to-end recovery latency. In a separate latency pass sample each decision with a monotonic clock from input submission to the returned disposition, including adapter work and per-call construction. Sort individual elapsed ticks and report nearest-rank p95 (ceiling of 0.95 times the count) per sample. Compare medians of the five sample p95 values within each identical workload and worker count. Do not pool cold and warm samples.

Count maintained production lines excluding comments and blanks, integration and packaging changes, rule declarations, duplicate guard sites and test code separately. Include all adapter glue. Compare the files and decisions that must change when adding the same guarded edge. Record package footprint, transitive dependencies, assembly boundaries and whether a package type escapes the internal surface.

For each survivor publish and execute the same differential consumer as self-contained untrimmed JIT, fully trimmed JIT and Native AOT on the available native Windows x64 host. Verify successful and rejected guarded decisions, retain warnings and sizes and compare against a package-free control. Require all three local cells for selection. A missing cell leaves that candidate inconclusive. Treat additional OS profiles and provider builds separately. Record unavailable hosts. This isolated screen cannot qualify [NF-033](../../../docs/specs/11-non-functional-requirements.md#nf-033-native-publishing-assessment-is-profile-specific-research) or issue #13. Their separate PackageReference-only release campaign and platform requirements remain unchanged. Missing release hosts preclude release claims but do not block a local design selection or independent review of adoption. An analyzer pass cannot replace execution.

#### Selection rule

Publish a side-by-side decision record with source revisions, reproducible commands, matrix coverage, failing cases, measurements and remaining uncertainties. Require correctness, existing authority and recovery guarantees, no extra store operation, unchanged public surface and satisfaction of the predeclared limits. Obtain one independent review of the comparison before migration.

Prefer direct adoption if it meets the contract with the least maintained machinery. Choose B only if it demonstrably reduces maintenance over C while keeping Stateless as the sole rule selector. Choose C when it meets the gates and the package adds more complexity than it removes. Retain the baseline when evidence is incomplete or no candidate earns the change. A package choice also requires explicit dependency approval and updated package provenance before production use.

### 1. Share evaluation mechanics and declare one policy per lifecycle

A rule answers “given this state, trigger and snapshot of facts, what action is legal?” The evaluator owns lookup, guard selection, ambiguity handling, the query and inspection. The lifecycle owns its vocabulary, predicates, legal edges and mapping to existing results. An instance owns its current state. Independent instances must evaluate safely in parallel. Share immutable definitions where possible and isolate any temporary mutable state per evaluation.

Use fluent declarations, mutually exclusive [guards](https://github.com/dotnet-state-machine/stateless#guard-clauses) and [introspection](https://github.com/dotnet-state-machine/stateless#introspection) from Stateless. Keep the design smaller than a workflow interpreter. Keep authoritative state external. Exclude side-effecting `Fire` calls, entry and exit actions, queued triggers, nested machines, hierarchy and a runtime registry from decision evaluation. Durable application still depends on the outcome of a fenced commit.

#### Candidate C API sketch

Build once per lifecycle. These excerpts use illustrative type names and show only part of each definition. A and B may use different internal types and method names. Compare their observable decisions against the same expectations.

```csharp
var workflow = TransitionTable<Status, Trigger, NoFacts, WorkflowReason>.Create();
workflow.Configure(Status.Pending)
    .Permit(Trigger.Start, Status.Running, WorkflowReason.Started);
workflow.Configure(Status.CancellationRequested)
    .Permit(Trigger.Cancel, Status.Cancelled, WorkflowReason.CleanupSettled)
    .Permit(Trigger.Terminate, Status.Terminated, WorkflowReason.Terminated);
var workflowRules = workflow.Freeze();
```

These are raw Core triggers. The owner supplies `Cancel` only after the existing election and required cleanup. A graceful cancellation request is a separate operation. The full table also retains workflow timeout from `CancellationRequested`. Keep the existing Core declaration as the single source when migrating, including an equivalent read-only view for existing consumers.

```csharp
var lease = TransitionTable<Phase, Signal, ReleaseFacts, LeaseReason>.Create();
lease.Configure(Phase.Quarantined)
    .PermitIf(Signal.Reconcile, Phase.Released,
        static f => f.Proof == Proof.Matched, LeaseReason.VerifiedRelease)
    .RevalidateIf(Signal.Reconcile,
        static f => f.Proof == Proof.Incomplete, LeaseReason.MissingEvidence)
    .RejectIf(Signal.Reconcile,
        static f => f.Proof == Proof.Foreign, LeaseReason.WrongIdentity);
var leaseRules = lease.Freeze();

// Optional read-only query for a snapshot of validated facts.
bool allowed = leaseRules.CanTransition(current, signal, facts);

// The applying path calls Decide once with current, protected facts.
var decision = leaseRules.Decide(current, signal, facts);
```

The second example classifies only a detached obligation. `Matched` means the existing evidence validator has checked the exact obligation, token, holder, generation, tickets and release binding. It permits preparation of the existing owner-fenced publication. It cannot release capacity again. Incomplete evidence preserves quarantine and the existing bounded recovery behavior. Foreign evidence retains the existing diagnostic mapping. No automatic retry is introduced.

| Decision | CanTransition | Meaning |
|---|---|---|
| Apply(target, reason) | true | Only result with a usable target. The owner still checks authority and performs the existing effect. |
| AlreadySatisfied(reason) | false | Return the original successful outcome and identity without advancing. |
| Reject(reason) | false | Preserve the specified error, conflict or invalid-input response. |
| Revalidate(reason) | false | Use the existing reconciliation path or yield. |

Each candidate must supply a result kind and typed lifecycle reason. Reserve distinct evaluator errors for unknown input, no matching rule and conflicting rules. A failed or default result cannot expose a usable enum target. Represent idempotency explicitly, for example through C’s `AlreadySatisfiedIf`. A missing trigger never silently succeeds. Any permitted self-transition must explicitly describe a real change to associated data.

#### Construction, matching and inspection

The API names below illustrate C. Evaluate equivalent behavior in A and B without requiring either to reproduce the builder.

1. `Configure` groups rules by source state. A trigger has either one unconditional rule or one or more named guarded rules. `Freeze` validates defined enum values and rejects duplicate declarations, duplicate rule identities and unconditional rules mixed with alternatives. For C, build an immutable index by state and trigger. In every candidate prevent rule changes after configuration.
2. Each guard is a pure predicate on a typed value snapshot. No captured instance, provider, service locator, clock, logging or asynchronous work. A programming error in a guard cannot grant permission or trigger a fallback. Preserve diagnostic context at the caller.
3. Evaluate the matching bucket against the same facts. With one match return its declared disposition. With zero matches refuse the transition. With multiple matches report a rule conflict and expose no target, even when two targets coincide. Arbitrary predicate overlap cannot generally be proven at construction. Verify overlap at evaluation and with independent matrix tests. Reordering declarations cannot change the decision.
4. `CanTransition` is exactly the test for an `Apply` decision. Applications consume `Decide` directly. Repeating checks has no effects. Inspect `Rules` as immutable metadata containing source, trigger, disposition, optional target, reason and stable guard identity. Inspection cannot run guards or expose instance facts. Compare this inventory with an independent expectation matrix. A generated graph cannot serve as its own correctness oracle.
5. Resolve domain precedence before matching. For example, [InstanceDecisionOrder](../../../src/OrcaCore.Core/Concurrency/InstanceDecisionOrder.cs) already elects prior final outcome, workflow deadline, termination, accepted cancellation, step deadline and eligible result in that order. Feed the elected signal into the policy. A generic first-match rule would silently change CR-030.

#### Assembly placement

Keep package types and evaluator internals behind their existing assembly boundaries. Both engines already have access to [Core internals](../../../src/OrcaCore.Core/Properties/AssemblyInfo.cs). Keep the workflow definition there and use its evaluator from Durable for protected obligations. Providers already share [Provider.Abstractions internals](../../../src/OrcaCore.Provider.Abstractions/Properties/AssemblyInfo.cs) and have no Core reference.

In A and B, test package references in the minimal set of consuming assemblies and include any shared adapter in the source inventory. Keep the dependency out of public signatures. In C, prototype linking the internal evaluator source into Provider.Abstractions using the existing [linked compile pattern](../../../src/OrcaCore.Core/OrcaCore.Core.csproj). Give the two internal builds distinct namespaces to avoid ambiguity in Durable. Keep the implementation identical and never pass the private evaluator types between assemblies. Verify both builds against the same independent vectors, package source inventory, native compilation constraints and assembly guards. This is one maintained implementation compiled into two assemblies. Reject new public surface, friend grants, unapproved dependencies or copied implementations. If the build layout conflicts with existing guards, stop that migration and record the obstacle for review.

A database predicate can implement the same rule directly. Retain independent parity checks for those predicates. Requiring every database operation to call the C# evaluator would risk a stale preflight read and an extra round trip.

### 2. Separate evidence, decision and effect

1. The existing owner, lock or provider transaction collects only the facts required by this operation. Keep ordering, evidence validation and sampling of authoritative time after any required lock wait.
2. Evaluate the local policy. Facts include the distinction between absent, stale, incompatible and positively verified evidence wherever the current contract distinguishes them. Resolve competing domain events through the existing election before matching mutually exclusive guards.
3. The existing owner applies the permitted decision at its existing atomic boundary. Preserve conditional updates, version checks, receipts, fences and exact row counts. No caller may retain a query result as an execution grant.
4. Across an await, lock wait, handoff or uncertain response that can invalidate a fact, discard the earlier decision. Reconcile or retry through the existing policy using the same identity. Preserve existing expiry bookkeeping even when settlement fails.

For a conditional SQL write, the database must evaluate live predicates in the statement or transaction. Use the same domain decision specification for the SQL predicates and the in-process policy, with provider parity tests. Do not add a SELECT to call C# first or move a database-time guard to a client. Diagnostic views consume committed facts, never grant authority.

### 3. Migrate in increasing order of risk

**Workflow commands.** Express the existing Core lookup through the shared evaluator, retaining its error mapping. Keep structured status derivation separate. A fiber blocking does not imply a workflow transition. Distinguish a request for cancellation from final settlement. Map accepted commands to existing Ephemeral mutations or Durable event production. Rehydration folds committed facts under its existing historical validation rules. It must not ask today's live owner whether yesterday's command was legal.

**Protected reconciliation.** Extract only repeated decisions about the same obligation and evidence. Preserve the difference between an active holder missing tickets and detached quarantine awaiting proof. Keep provider acceptance, lexical phase and confirmation publication separate. The existing confirmation policy continues to own publication. Use its six edges as a parity fixture without mixing those states into the obligation table. Retain the earlier parent-advance race and post-acceptance owner contention as independent controls when integrating Stage 2.

**Outbox settlement.** Declare current-attempt mark, release and poison using the provider-local build of the shared evaluator where settlement is in process. Keep worker eligibility, delivery kind, entered-attempt requirements, materialization failures and explicit release distinct. A retryable result and release can have different bookkeeping. Keep claim selection, recovery, redrive and DAG notice replacement in their existing owners. Exercise them as intervening operations.

### 4. Decide whether the extraction earns its cost

First exercise the same evaluator with the workflow and protected obligation tables. Require the second table to add only domain types, declarations and adapters. Count independent decisions about the same edge and list all mutation sites before and after each slice. Retain an extraction when it removes a second decision or proves an existing sole owner is used consistently, with a named test detecting a bypass. Compare provider calls, hot-path allocations, persisted bytes and effect history against a pinned build. Reject wrapper-only churn, added I/O or a second rule source. Record a justified no-change outcome if an existing owner is already sufficient.

## Risks / Trade-offs

- A stale positive query can race cancellation or expiry. Force those changes between query and apply on every relevant provider.
- A complete-looking table can erase mode-specific behavior. Separate shared semantic rows from engine and provider adapters. Test the old and new paths against an independent oracle.
- A missing edge may be a latent defect. Record the reproducer and governing requirement, withhold that migration and resolve it separately. Do not automatically bless the observed behavior.
- A source scan can mistake projections for decision owners. Inventory semantic write sites and verify behavior with tests that inject wrong edges or bypass guards.

## Migration Plan

Review and synchronize the two additive requirements first. Characterize the baseline, run the [comparison](#compare-three-implementations-before-migration) and record the reviewed decision. Migrate only the selected approach and independently verify each bounded slice. A candidate may be compared offline using the same facts. Never execute effects twice for comparison. Reverting a slice restores the earlier implementation without rewriting stored records or rewinding the database. Reopen test data with the baseline after interrupted transitions.

## Open Questions

Which existing assignments are only projections? Can each provider retain identical atomic predicates without an extra read? Can Stateless supply the typed outcome directly, or does a thin adapter reduce maintenance enough to justify the dependency? Resolve these questions with the inventory, parity tests and before/after evidence.
