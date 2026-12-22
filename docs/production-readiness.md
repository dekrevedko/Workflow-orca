# OrcaCore Production Readiness Notes

As of 2026-12-14, `1.0.0-rc.1` is published as a prerelease. Stable 1.0.0 is pending. The optimized RC1 packages passed the documented library qualification and local operator drills; each actual deployment must separately qualify access, alert delivery, recovery and failover. There are no external users yet, so operational feedback from external deployments is not available. Package-author signing and SourceLink remain deferred.
[RC1 qualification](releases/1.0.0-rc.1/README.md) · [Package installation](packages.md) · [Stable readiness](release-1.0.0-draft.md)

The exhaustive first-release package manifest is `OrcaCore`, `OrcaCore.Core`,
`OrcaCore.Engine.Ephemeral`, `OrcaCore.Runtime.Protocol`, `OrcaCore.Provider.Abstractions`,
`OrcaCore.Engine.Durable`, `OrcaCore.Durable.Hosting`, `OrcaCore.Providers.InMemory`,
`OrcaCore.Providers.PostgreSql`, `OrcaCore.Providers.SqlServer`, `OrcaCore.Dag`, and
`OrcaCore.Dag.Hosting`. `OrcaCore` is the
primary application contracts/authoring package, not a dependency-only meta-package. Phase 0 packs
these exact IDs as `0.0.0-phase0` to `artifacts/phase0-packages`; clean fixtures restore them via
`PackageReference` only. Before use, the feed is rebuilt from the current source and checked against
the approved normalized source SHA-256 record plus the current Release assemblies. This local feed
is test evidence, not a publication commitment.

The approved first-release surface is [spec 17](specs/17-selected-mode-capability-matrix.md).
Release CI exercised 34 Task 8.10 criteria, 94 compiled test rows, and both packed
journeys on the released source. The DAG progression record covers PostgreSQL and experimental
SQL Server restart and cancellation cases. [Release acceptance evidence](https://github.com/dekrevedko/Workflow-orca/actions/runs/47593733696) ·
[DAG qualification](../openspec/changes/admit-durable-dag-run-progression/artifacts/task-3-1-final-qualification.md) ·
[Implementation tasks](../openspec/changes/reshape-developer-facing-interfaces/tasks.md)

## Candidate companion qualification

The candidate package checks cover a typed DAG dependency and cancellation, plus a simulated
protected Job journey. The opt-in real-cluster probe passed stale-UID and nonterminal report
cases using Docker Desktop Kubernetes 1.36.1 and PostgreSQL 16. It verified worker replacement
while the original Job was running, trusted stop confirmation, and successor completion.
These results apply to candidate assemblies. EKS authentication has a separate deployment qualification scope. [Run the Kubernetes companion probe](../eng/qualification/KubernetesCompanion/README.md)

## Native package qualification

The bounded public ephemeral recipe passed 392 cases in JIT, full trimming, and Native AOT on Windows Server 2025 and Ubuntu 24.04 x64 using the optimized RC1 packages. It does not qualify durable or DAG workloads for AOT. [RC1 native evidence](releases/1.0.0-rc.1/README.md#optimized-rc1)

## Durable storage support

PostgreSQL is the v1 production storage target. SQL Server is experimental.
SQL Server stores workflow facts and stream heads separately from indexed work,
timer, subscription and recovery records. Unrelated starts can commit independently.
Operations that share a key or capacity still compete. DAG streams use dedicated
relational tables. Both providers run the correctness and restart suites.

Resource pools and governance each retain a shared document. Governance reads can
still transfer the full retained history. Broad maintenance can still block workflow
operations. SQL Server has no qualified scale envelope. Production support requires
indexed governance storage and measurements against defined mixed-load latency
and throughput targets.

## DAG observer envelope

A run allows up to 64 live provider registrations across hosts. Callers waiting at the same run
version on one host share a registration. Each caller can cancel independently and receives its
own public snapshot. At capacity a pending public wait raises `DagObserverCapacityException`
after one authoritative recheck. An observed terminal or integrity-fault state takes priority.
Internal child observation keeps its local wake and shares a bounded recheck under saturation.

During a prerelease upgrade, stop all old observer hosts and let their leases expire before
starting capped hosts. Fresh databases enforce the bound immediately. The measured envelope
covers one writer on one run at a time and keeps PostgreSQL and experimental SQL Server timing
results separate. [Observer qualification](../openspec/changes/bound-dag-observer-admission/artifacts/qualification.md)

## Durable source verification

- **Ownership across restart.** A stale continuation claim cannot release a replacement's lease.
  DAG child-notice redelivery preserves the recorded join outcome. Restart cases ran on PostgreSQL
  and SQL Server. [Models and recovery evidence](../verification/tla/README.md)
- **Resource governance.** The provider reads the latest committed partition state for recovery.
  A losing workflow append leaves the winning occurrence's ticket intact. Increasing pool capacity
  commits the new capacity and the eligible FIFO grants together. A live head that cannot fit
  still blocks younger requests for other pools. Both SQL providers passed the four resize cases
  and all ten grant ownership and recovery cases. [Canonical FIFO requirement](../openspec/specs/durable-runtime/spec.md#requirement-capacity-increases-grant-the-eligible-partition-fifo-prefix) ·
  [Hosted provider results](https://github.com/dekrevedko/Workflow-orca/actions/runs/45307879796)
- **Contention.** A governance mutation can exhaust its 32 attempts. Both providers preserved
  the ticket, waiter, and capacity when conflicts were forced, and the operation succeeded on retry
  after contention subsided. [Retry evidence](../openspec/changes/grant-fifo-waiters-on-pool-upsize/validation.md#conflict-exhaustion)
- **Ephemeral retention bursts.** The index keeps steady-state eligibility selection incremental.
  An 80,000-entry expiry wave held the shared gate for about 64–71 ms in the measured workload.
  The next retention change depends on an application admission-latency target at that scale.
  [Retention measurement](../tools/measure-ephemeral-retention/README.md)
- **Durable state before initialization.** A known instance with no committed state raises
  `WorkflowStateUnavailableException` from `GetStateAsync`. `GetSnapshotAsync` can still report
  its lifecycle status. [State-query contract](specs/09-requirements-management-operations.md)

Ephemeral wait ownership passed all twelve per-target TLC searches at the original pilot bounds.
They cover same-key contention, all four key-isolation cases and conditional progress. The original
joint searches remain inconclusive. [Bounds, assumptions and evidence](../verification/tla/wait-ownership/full-bound-results.md)

## Delivery Guarantees

- Durable mode targets at-least-once outbox dispatch.
- Durable mode targets exactly-once committed effect per workflow instance through
  event-id deduplication and serialized expected-version commits.
- OrcaCore does not claim exactly-once delivery to external systems. External consumers
  must remain idempotent.
- Ephemeral mode is in-process only. Its lifecycle events and state are queryable only while
  process-owned runtime state exists; no first-release Saga surface is claimed.
- `Wait` is the single public event-suspension concept. Durable hosts may evict and rehydrate any
  parked wait without changing workflow meaning; `WaitLong` is removed rather than aliased.
- Each step attempt receives a fixed-codec detached copy of committed state and may use
  `StepContext<TState>.ReplaceState`; failed/timed-out/fenced copies cannot commit. V1 fixes the
  certified format to `orcacore-json-v1` and has no serializer replacement hook.
- Durable ingress checks global `EventId` plus the full normalized-envelope fingerprint before
  route state. Direct, correlation, definition-fanout, and start-or-deliver routes retain accepted
  ownership before a wait exists; fanout snapshots the current nonterminal target set once and
  deduplicates per target. Only `Accepted` or `Duplicate` permits source acknowledgement.
- Typed workflow and DAG registration/start results remain inspectable closed unions;
  `GetHandleOrThrow()` is a cast-free success projection, not a replacement for conflict
  inspection. Durable `WaitForOutputAsync` rechecks on local commit hints. After a pending read,
  it schedules another read within one second to observe completion on another host, subject to
  provider and scheduler availability. Ephemeral output waits and DAG terminal waits use
  notifications without periodic reads. Caller cancellation ends only the local wait.
- `WithStepTimeout` fences one attempt. `CompleteWithin` preserves the original absolute workflow
  deadline across `ContinueAsNew`. The stable operation ID survives retries and takeover, while
  the attempt ordinal identifies a specific attempt for diagnostics. For external work, use
  the operation ID to create or observe the same operation. Reuse protected capacity only after
  trusted stop evidence or authoritative completion.
- A fixed outcome names the workflow's decision. A typed output carries application data on
  successful completion. The host execution-path ceiling, step-type throttle, ephemeral
  transient pool, durable resource ticket, and per-run DAG child ceiling each govern a
  different lifetime. The [concurrency contract](specs/17-selected-mode-capability-matrix.md)
  defines what each releases and retains.
- Durable resource capacity is owned by one serialized governance aggregate per configured
  provider partition. `AcquireResources(request, body)` is legal only at a durable root, inside
  root `If`/`While` bodies, and in independent durable branch/item bodies when no live ancestor
  lease exists. Retryable timeout, ambiguous submit, and recovered in-flight work retain the same
  operation/token/tickets/capacity in `AmbiguousHeld`; if ambiguity survives scope exit,
  exhaustion, cancellation, deadline, termination, or abandonment, it transfers atomically to
  `Quarantined` before parent/join progression. Review time marks ownership for reconciliation;
  there is no force release, renewal, expiry reclaim, or time-only reclaim.
- The four deterministic resource-reservation crash barriers are friend-only test seams named
  `WorkflowPendingObligationCommitted`, `GovernanceReservationCommitted`,
  `WorkflowActivationCommitted`, and `GovernanceOwnershipConfirmed`. They expose immutable
  correlated facts only and are not future public API.
- DAG mapping code is opaque. The runtime validates `OutputOf` access after direct dependencies
  succeed and before mapped-input commit or child start; invalid access/projector failure records
  `DAG_INPUT_MAPPING_INVALID` and starts no child for that node. `MaxConcurrentNodes` counts
  admitted nonterminal children even while parked, and v1 makes no DAG visualization promise.
- Durable history retention is policy governed. Providers are not required to retain full
  stream history forever, but must preserve the active retention window and essential
  operational facts required for management, recovery, audit, and compliance-oriented
  inspection.
- Definition-driven durable execution is production-gated on document 16: durable
  interpreter, execution-position envelope, lane host, restart-safe continuation signal,
  hard segment budgets, and provider certification. Manual `DurableCommandProcessor` tests
  are useful lower-level coverage but are not sufficient for a production durable engine
  claim.

## Security Checklist

- The library exposes no network listener by itself. Host applications own every HTTP,
  queue, worker, dashboard, and operator-facing endpoint.
- Host applications own authentication, authorization, tenant isolation, rate limits, and
  destructive-operation approval for management commands.
- V1 operator actions are cancellation request, termination, durable pool resize, and trusted
  protected-work stop/fence confirmation. They must be protected by host policy before exposure.
  Pause, resume, failed-instance retry, archive, purge, and force release are not v1 operations.
- Payloads are opaque data at provider boundaries. Do not add dynamic type resolution from
  untrusted payload content.
- Providers and dispatchers must keep credentials in host configuration or platform secret
  stores. Do not bake credentials into workflow definitions or serialized payloads.
- Destructive retention commands must preserve active instances and in-flight dispatch
  safety.
- Durable management termination requires explicit destructive safety confirmation in the
  library API. Host applications must still authenticate and authorize the operator before
  passing that confirmation. Retention/purge remains provider/host policy outside the v1 public
  management surface.
## Versioning Policy

- RC1 is a published prerelease. The [1.0 compatibility target](releases/1.0.0-rc.1/compatibility.md) describes the intended 1.x policy; stable 1.0.0 remains pending.
- Preview store migration, mixed-version writers and cross-version rollback require separately qualified paths.
- Breaking changes must update implementation docs, provider certification expectations,
  and sample host guidance in the same change.
- Structural fingerprints cover inspectable authored structure only. Changing selector,
  projector, merge/output code, step construction/configuration, DAG mapping, or external-request
  construction requires a new `DefinitionVersion`; opaque-code changes are not fingerprint
  conflicts in v1.
- Provider schemas need explicit migration notes before any production packaging gate.
- DynamoDB implementation is deferred. Shared provider contracts should remain compatible
  with a future adapter, but no AWS package or table design is part of this run.
- `OrcaCore.Dag` is optional and outward-dependent; `OrcaCore.Dag.Hosting` is the only bridge to
  the named/versioned internal child seam in `OrcaCore.Durable.Hosting`. Kubernetes, AWS, job scheduling, and their
  SDK/DTO types live in companion projects (which may share the solution) and never enter an
  OrcaCore public signature or the primary application package dependency closure.

## Benchmarks

BenchmarkDotNet scenarios live in `benchmarks/OrcaCore.Benchmarks`. Normal PR CI
builds the benchmark project but does not run benchmarks.

Run a short local smoke pass:

```powershell
dotnet run --project benchmarks/OrcaCore.Benchmarks/OrcaCore.Benchmarks.csproj -c Release -- --filter *ProviderCommitBenchmarks.AppendCommitBatch* --job Dry
```

Run the full local benchmark suite:

```powershell
dotnet run --project benchmarks/OrcaCore.Benchmarks/OrcaCore.Benchmarks.csproj -c Release
```

The current suite covers the ephemeral execution loop, provider
serialization/materialization, management query/projection path, resource pool and timer
scheduling, and provider commit path. External provider benchmark profiles and hard
threshold gates are later production-readiness work.

## Sample Host

The sample host at `samples/OrcaCore.SampleHost` must migrate to Microsoft hosting's exact
role-specific OrcaCore registration:

- `AddOrcaCoreEphemeralEngine(EphemeralEngineHostOptions)` for an ephemeral execution role, or
  `AddOrcaCoreDurableEngine(DurableEngineHostOptions)` for a durable execution role including its
  hosted loops. One service provider cannot select both engine roles. The durable engine owns
  `IWorkflowEventIngress`; the application registers an `IWorkflowEventDispatcher` implementation
  that the durable engine consumes for authored `Publish`. The ephemeral role exposes neither port.
- `AddOrcaCoreDurableEventIngress()` for a definition-less callback role; it owns durable event
  persistence and continuation handoff but does not register a definition registry, execution
  worker, timer/reconciliation loop, or DAG coordinator.
- `AddOrcaCoreInMemoryDurableProvider()` only for development/tests; it makes no process-restart
  claim. `OrcaCore.Dag.Hosting.AddOrcaCoreDag(DagHostOptions)` adds only DAG
  coordinator/registry on top of a durable-engine role.
- There is no catch-all `AddOrcaCore`, separate `AddOrcaCoreHostedServices`, implicit mode
  selection, serializer replacement hook, provider alias, or direct configuration-binder surface
  in v1. `OrcaCore.Engine.Ephemeral` owns
  `OrcaCore.Hosting.OrcaCoreEphemeralEngineServiceCollectionExtensions`, while
  `OrcaCore.Durable.Hosting` owns the separate
  `OrcaCore.Hosting.OrcaCoreDurableEngineServiceCollectionExtensions`; neither class is split
  across assemblies.
- Durable hosted loops execute outbox, timer, continuation, and resource-governance review/
  reconciliation work; review deadlines never release capacity by elapsed time.
- `OrcaCore.Providers.PostgreSql` owns exactly
  `OrcaCorePostgreSqlProviderServiceCollectionExtensions.AddOrcaCorePostgreSqlDurableProvider(IServiceCollection, PostgreSqlDurableProviderOptions)`.
  The one call registers the complete certified production durable role. Its programmatically
  constructed get-only `ConnectionString` and `Schema` are copied and rejected when null, empty,
  or whitespace before any partial provider services become visible; there is no raw-string or
  configuration-binding overload. `OrcaCore.Providers.SqlServer` owns the equivalent complete
  certified experimental role through `AddOrcaCoreSqlServerDurableProvider(SqlServerDurableProviderOptions)`.
- Provider/operator services own retained operational statistics and maintenance/retention through
  `IWorkflowOperationalStore` and `IWorkflowProviderMaintenanceStore`; applications receive no
  broad enumeration/statistics or public archive/purge surface.

The ordinary sample flow keeps the closed registration/start results available for conflict
inspection, uses `GetHandleOrThrow()` for the success path, and awaits
`start.WaitForOutputAsync(token)` rather than polling snapshots.

The ephemeral retention contract (MG-054–058) is implemented and independently source-approved.
The [fresh local package-consumer experiment](../openspec/changes/add-ephemeral-terminal-retention/artifacts/final-consumer-2026-10-18/experiment.md)
measures payload and runtime/facade/start ownership after 1,024 finite jobs in one host. Candidate
packages obey the configured count of 16; omitted-policy counts grow with the jobs. These are
local candidate packages qualifying the reviewed implementation now shipped in
`0.1.0-preview.2`; preview 1 predates retention. Final integration review completed in PR #7. Omitted retention keeps accepted-instance/key lifetime
unchanged; aborted unaccepted starts must still terminally fence and clean up after settlement
in both policy modes. Opt-in count/age retirement is not a public purge/history API, durable
retention, active-instance ceiling, byte/RSS cap, or proof of physical stop. A completed result
can be retired between `Accepted` and output-wait admission: not-found then does not mean the
run never started, and key replay may repeat effects. Size the count for the start-to-observe
gap and use independent effect deduplication where needed. The experiment separately reports
allocation, diagnostic-GC heap data, owned metadata and process memory; it establishes no total
byte/RSS ceiling or working-set decline guarantee. OB-026 requires internal abort fences to be distinguished
from application-issued termination metrics.

The sample may intentionally use the development/test in-memory provider so it can build and
smoke-test without external infrastructure, but it must not imply restart durability.

The independently reviewed issue #2 implementation ships in `0.1.0-preview.2`.
Its ephemeral
lifetime is automatically owned by the existing engine role. Use the engine guide's
ordered Generic Host drainer (registered after the engine; sequential stops and one
shared budget), explicit-host owner, or controlled plain-DI submitters. Retain the
actual host/provider/scopes on Incomplete. Drain initialized pending starts to Accepted
before awaiting their handles; only Stopping elects abort. Capture existing stuck-step/
lifecycle diagnostics before stop, since Incomplete has only a count. The Section 3
package-only consumer exercises dependency sentinels and all three recipes; sample
source is unchanged. Preview 1 predates the shutdown API; use preview 2 or later.

## Native publishing assessment (approved 2026-10-21)

Issue #3's exact package/type/RID/toolchain assessment is independently approved
at 7639189 / verdict baae5ad. Both native JIT controls pass sixteen scenarios.
Trimmed/AOT defaults and JSON-reflection-enabled extras remain unsupported, so this
adds no general native-support or production-readiness badge. All findings and
unavailable unsupported-workload metrics are retained. Process-memory and managed-
heap observations keep their separate meanings and host-specific names.

## Issue #13 native recipe qualification (2026-10-28)

User-approved corrected checkpoint d8c55f3 / review-only child 25fa36c qualify
this source's bounded public ephemeral recipe. Native run 40762764617 passed
self-contained JIT, full trimming and Native AOT on Windows Server 2025 win-x64
and Ubuntu 24.04 linux-x64. The recipe subsequently shipped in preview.3.
Preview.2 retains its earlier trimming and Native AOT assessment. See [the qualified recipe](ephemeral-native-support.md).

The approved metadata API, process seal, static bootstrap and explicit .NET 10
F1 admission restriction are implemented. Six real native public-package cells
pass 384 case executions, all original journeys/NS groups/subcases, exact source/
package/harness identity and individual diagnostic gates. Full validation passed
969 unit, 188 provider/integration and 309 Infrastructure cases, fifty unfiltered
dotnet test stress runs and 79.3357% CI engine line coverage. This is bounded
compatibility evidence, not a stable-release or general production-readiness badge.
No blanket suppression, private roots, reflected JSON switch or successful
publish substitutes for execution. No faster/smaller, provider/DAG, additional
RID or all-package claim is made. Existing CI coverage/publication facts and
shutdown/retention limitations remain unchanged. [NF-034, AC-563–574]

## SQL Server workflow storage

The current source build uses an incompatible [workflow storage format](specs/10-provider-model-and-extensibility.md#independent-workflow-storage-and-conversion).
Use an empty schema for a new deployment. Startup rejects incompatible or unpublished
stores. Never edit the journal or run mixed writers.

For a populated predecessor, follow the [offline conversion guide](../openspec/changes/isolate-workflow-storage-contention/artifacts/cutover.md).
It supports only the verified `045b4caa` layout. Fence every writer, restore a checked
backup in isolation, and verify the manifest and publication receipt before routing
traffic to the new database. If publication is uncertain, keep both sides isolated.
After any new acceptance or external effect, recover forward or reconcile every
subsequent write and effect before restoring. Keep unsupported databases intact.
