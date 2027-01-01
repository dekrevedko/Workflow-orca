# Stage 2.3 contract for review

The merged [PR #143](https://github.com/dekrevedko/Workflow-orca/pull/143) and `739d9585` have the same tree. Integration `ba642b4c` has the same tree as `b158355e`, including the [verified-stop fix](qualification.md#verified-stop-follow-up-before-stage-23). Review the ten additions under [this change](../proposal.md), the [design](../design.md), [examples](examples.md), [provider contract](provider-integration.md) and the budgets below as one contract. Leave managed integration and predictive scheduling pending.

## Public contract

- In `OrcaCore`, expose `ExecutionResourceName.Create(string)` with ordinal value equality and `Value`, and a non-inherited, single-use class attribute `UsesResourceAttribute(string resource, string? workloadClass = null)`. Reject whitespace-only values, edge whitespace and embedded NUL. Never trim, fold or normalize names. Null class denotes unclassified work.
- Add `UsingResource(ExecutionResourceName resource, string? workloadClass = null)` returning the same concrete builder on Ephemeral and Durable workflow, nested, branch and item builders. Keep lease builders closed. Match the existing named-step decorator rules in §17 including either order with retry and timeout. Reject lambda placement, duplicate fluent declarations, conflicting defaults, either ordering with a transient pool and defaults under a protected scope. Report the offending location. Inspect metadata only on the exact type selected by `Then<TStep>()`. Preserve trimming. Write a distinct length-delimited resource field only for a bound occurrence, with explicit class presence. Exclude declaration spelling and operational limits.
- In `OrcaCore.Hosting` both engine options gain `ExecutionResourceCatalog ExecutionResources { get; init; }` defaulting to an empty immutable catalog. The [catalog builders](../design.md#proposed-v1-surface) exist only for configuration. Freeze copies on completion. Reject duplicate keys, scope selections, classes, constraints or custom policies. `ForClass(name)` declares a valid class with an optional ceiling. A ceiling needs a concurrency limit and cannot exceed it. Require at least one built-in constraint. A total rate alone is valid.
- Preserve the registration result hierarchy and [precedence](../design.md#compatibility-and-installation). Add one sealed compatibility case `ExecutionResources` with a defensive, nonempty issue list. An issue carries the typed resource, nullable class and reason from MissingKey, UnknownClass, UnsupportedScope, UnsupportedProvider, IncompatibleProfile or LegacyThrottleConflict. Sort by ordinal key, null-first ordinal class, then reason name. Preflight before any staged installation. Reject distributed scope on Ephemeral and any provider missing the required protocol. A provider without transactional local admission and recoverable intent must reject Durable ordinary bindings until those operations exist. Never ship a permissive fallback.
- Host policies use [decision 6](../design.md#6-keep-advanced-policy-code-outside-authority). Use a nonempty ordinal identity and digest plus positive integer version. Snapshots include only configured classes and bounded counts, candidate wait age, remaining slots when limited, sampled coordinator time and revision. Callbacks are synchronous, pure, thread-safe and required to return promptly. Validate finite positive durations without arithmetic overflow. Invalidate on any intervening demand, capacity or window transition and at the exclusive validity boundary. Re-evaluate outside exclusion. Invalid results and exceptions defer with a bounded retry and a diagnostic. Never charge or convert a policy fault into a step failure.

## Execution boundary

On local admission compare the oldest eligible request against all constraints together. Use monotonic elapsed time. Cancellation before selection unlinks the exact request and prompts selection. After selection but before authorization, abandon a tentative reservation only on definite rejection. Commit a start once per authorization. A physical return (including throw) frees the exact slot once. A logical timeout or cancellation cannot free a still-running body. Preserve independent path and fan-out limits. Each host owns one coordinator across its definitions.

For Durable local admission hold provisional concurrency and rate capacity while a conditional write is outstanding. An unresolved debit remains unavailable even past a full window. Resolve by dispatch identity, without a worker visit. On success retain the local charge for a complete window from observed confirmation, conservatively later than authorization. A rejected write releases the provisional debit. No other host inherits those local debits. The [provider order](provider-integration.md#transaction-review) and irreversible stop rules apply unchanged to distributed grants. Shared storage is reserved before authority. A live admission cannot acquire an earlier reservation from inside the authority lock.

## Acceptance map for synchronization

The [combined checkpoint](combined-openspec-provenance-2026-12-24.md) moves
these six identifiers forward by two to keep the terminal observation IDs.

| ID | Numbered sources | Capability and minimum oracle |
|---|---|---|
| AC-701 | 03, 04, 08, 17 | workflow-authoring. Eight builders, exact defaults, same normalized identity, repeated occurrences, unchanged unbound fingerprints, illegal composition and trimming |
| AC-702 | 09, 15, 17 | developer-facing-surface. Immutable catalogs, sorted registration failures, no partial startup, policy fault and stale decision |
| AC-703 | 04, 08, 11 | runtime-resource-governance. Physical peak, slow class, independent hosts, rolling burst at the boundary, lanes, non-barging and cancellation |
| AC-704 | 06, 10, 16 | durable-persistence-and-outbox. Exact decision replay, lock order, no partial debit, recoverable wait and cleanup |
| AC-705 | 06, 09, 15, 16 | durable-runtime. Freeze at irreversible stop, no protected release, bounded discovery after lost signals, ninth unrelated job progresses |
| AC-706 | 11, 12 | quality-and-verification. Per-policy samples, independent #77 negative and verified-stop controls, provider measurements and release review |

## Measurement contract

Freeze the control at `b158355e` for PostgreSQL and separately for experimental SQL Server. For each provider run one warmup and at least five interleaved pairs alternating control order, same topology, versions, data, worker limits and seed. Use 10,000 named one-write jobs per run, one host, eight workers, identical empty initial queues and no retries during the uncontended measurement. Run unbound against unbound, then four externally paced jobs in flight against the same pacing with a four-slot cap and no rate limit. Measure accepted-to-output p95 and completed jobs per second, excluding warmup. Compute the median candidate/control ratio per metric. Preserve raw timings, failures and statement counts. Add the three-host distributed comparison at activation.

| Provider | Unbound throughput / p95 | Four-slot throughput / p95 | Extra unbound statements / periodic permit writes |
|---|---|---|---|
| PostgreSQL | ≥0.95 / ≤1.10 | ≥0.85 / ≤1.25 | 0 / 0 |
| Experimental SQL Server | ≥0.95 / ≤1.10 | ≥0.85 / ≤1.25 | 0 / 0 |

Retain stricter existing storage gates. Inconclusive or incomplete results require repetition. Qualification, including the [separate endurance runs](qualification.md#provider-proof-and-proposed-release-gate), remains outstanding. These limits establish comparison criteria only.
