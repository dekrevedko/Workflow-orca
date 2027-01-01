# 15. OpenTelemetry Observability & Logging (OB)

Scope: runtime **telemetry** — structured logs, metrics, and distributed traces — that powers
operator **system dashboards** with deep insight into **running workflows**. This document
complements, but does not replace, document 09's exact instance-handle snapshots, lifecycle
events, host/operator projections, and DAG reconstruction (MG-002/020/030/031/032). Public
`Statistics()` is deferred even though the same internal projections may feed telemetry.

**Primary goal:** an operator viewing a Grafana / Datadog / Azure Monitor / similar dashboard
SHALL be able to answer, without ad-hoc host instrumentation:

- How many workflows are running, waiting, stuck, or failing — and **for which definitions**?
- What are they **blocked on** (wait event names, timers, resource pools)?
- Is the engine **healthy** (outbox backlog, commit latency, dispatch failures)?
- **Which instances** explain a spike — and what happened on each (logs correlated to metrics)?
- For DAG/child runs: how is the **run progressing** node by node?

---

## 15.0 Interpretation and conformance evidence

This document defines the observability contract; it does not embed a dated inventory of product
source. Current implementation status, exact instrument coverage, and host-loop evidence belong in
the active OpenSpec task graph and immutable review packets, where they can be reproduced against a
frozen target.

The first-release boundary is stable: product libraries emit only BCL diagnostics, the application
host owns OpenTelemetry SDK and exporter registration, and application workflow handles expose the
closed instance projections defined by document 09 rather than broad statistics or provider query
surfaces. Provider/runtime projections may support operator diagnostics without becoming public
application APIs.

---

## 15.1 Architecture boundary

### OB-001 BCL instrumentation in library; OTel SDK in the host application
Core (`Abstractions`, `Core`, engines, providers) SHALL emit diagnostics through BCL APIs only:
`ILogger<T>`, `System.Diagnostics.ActivitySource`, and `System.Diagnostics.Metrics.Meter`.
No OpenTelemetry NuGet dependency SHALL appear in any first-release OrcaCore product package
(IOQ-5).

### OB-002 Hosting wires exporters
The host application MAY use standard OpenTelemetry registration APIs to register
`MeterProvider`, `TracerProvider`, and `LoggerProvider` exporters (OTLP gRPC/HTTP, Prometheus,
console) and connect them to OrcaCore's documented BCL sources/meters/loggers. Exporter
endpoints, sampling, and configuration binding remain host-owned. V1 exposes no
`AddOrcaCoreOpenTelemetry`, OrcaCore OTel options, or `IConfiguration` overload.

### OB-003 No logging in Abstractions
`OrcaCore.Abstractions` SHALL remain free of `ILogger` references (02 §5). Contracts MAY
define telemetry attribute names and observer interfaces; implementations live in engines,
providers, and hosting.

### OB-004 Product events ≠ telemetry spans
Lifecycle events (MG-020/021) are **product records** for operators and integrators — committed
durably via outbox where required. They SHALL NOT be the sole observability mechanism.
Telemetry (logs/metrics/traces) is **diagnostic**, best-effort at the process boundary,
and MAY be sampled or dropped without affecting workflow correctness.

---

## 15.2 Dashboard insight model

### OB-010 Dashboard-first signal design
Every metric and high-value log line SHALL be designed so a dashboard panel or alert rule
can be built from **documented instrument names and attribute keys** without reading source
code. A companion **dashboard catalog** (SHOULD ship with hosting docs) lists recommended
panels, PromQL/LogQL examples, and alert thresholds.

### OB-011 Workflow-centric dimensions
Telemetry SHALL use a stable, low-cardinality attribute set so dashboards can slice running
work by workflow semantics. Required dimensions (when applicable):

| Attribute key | Source | Dashboard use |
|---------------|--------|----------------|
| `orca.execution.mode` | `ephemeral` \| `durable` | Mode comparison |
| `orca.definition.id` | `DefinitionId` | Per-workflow-type panels |
| `orca.definition.version` | `DefinitionVersion` | Version rollout monitoring |
| `orca.definition.fingerprint` | structural plan fingerprint | Structural drift diagnostics; opaque code changes use `DefinitionVersion` |
| `orca.instance.id` | `InstanceId` | Drill-down (logs/traces; **avoid** high-cardinality metric labels in aggregate panels) |
| `orca.root.instance.id` | lineage | DAG/run-level aggregation |
| `orca.parent.instance.id` | lineage | Child-workflow panels |
| `orca.dag.node.id` | `DagNodeId` | DAG node drill-down; aggregate only where bounded by one plan |
| `orca.status` | `WorkflowInstanceStatus` | State funnel |
| `orca.step.path` | active step | Step hot-spots |
| `orca.step.operation.id` | `StepOperationId` | External-effect/retry correlation (logs/traces only) |
| `orca.step.attempt` | durable policy `AttemptNumber` ordinal | Retry diagnostics; host-loss replay may repeat the ordinal (logs/traces only) |
| `orca.workflow.deadline` | runtime-owned absolute workflow deadline | Deadline correlation (logs/traces only) |
| `orca.wait.deadline` | active wait deadline | Wait-timeout correlation (logs/traces only) |
| `orca.step.attempt.deadline` | runtime-owned policy-attempt deadline | Attempt-timeout correlation (logs/traces only) |
| `orca.step.attempt.outcome` | runtime-owned policy-attempt outcome | Retry/timeout reconstruction (logs/traces only) |
| `orca.wait.event_name` | active wait | Blocked-on-external-event heatmap |
| `orca.outbox.kind` | outbox record kind | Dispatch breakdown |
| `orca.command.type` | command discriminant | Command throughput |
| `orca.event.type` | event discriminant | Event throughput |
| `orca.provider.name` | provider plugin | Provider health |

`orca.instance.id` and `orca.step.operation.id` MAY appear on **logs and traces** always; on
**metrics** they SHALL appear
only on fine-grained instruments explicitly marked `high_cardinality=true` in the catalog
(e.g. per-instance gauges for management export), not on aggregate counters/histograms used
for fleet-wide dashboards.

The v1 application-facing snapshot has deliberately narrower fact ownership. A terminal workflow
timeout is visible on `WorkflowInstanceSnapshot` through its `Status` and `Failure`; the active
structural wait deadline belongs to `ActiveWaitSnapshot`. The absolute workflow deadline and the
active policy-attempt ordinal, deadline, and outcome remain runtime/log/trace or advanced
operational facts rather than new v1 application snapshot/history fields. Lease quarantine and
protected-work review remain in their separate lease-diagnostics surface.

### OB-012 Insights the dashboard MUST support
The combined metrics + logs surface SHALL enable these operator questions:

1. **Fleet health** — non-terminal instance counts by status and definition; stuck count;
   oldest active instance age; resource-pool wait depth.
2. **Blocking analysis** — active waits grouped by `orca.wait.event_name`; timer backlog;
   instances in `Waiting` longer than threshold.
3. **Throughput** — commands processed, events applied, steps completed/failed per minute
   by definition.
4. **Latency** — command processing duration, provider commit duration, step execution
   duration, outbox dispatch duration (histograms with p50/p95/p99).
5. **Durable pressure** — pending/retryable outbox count, stream event growth rate,
   checkpoint lag, dispatch poison count (DU-052, MG-031).
6. **Failure drill-down** — from a failed-instance metric or alert, correlated logs/traces
   for the same `orca.instance.id` showing last command, last step, error summary, and
   outbox dispatch failures.
7. **DAG/run progress** — child nodes by status under `orca.root.instance.id`; optional
   metric `orca.dag.nodes` with labels `node_id`, `status`.

---

## 15.3 Metrics requirements

### OB-020 Meter naming
Meters SHALL be named per assembly: `OrcaCore`, `OrcaCore.Engine.Ephemeral`,
`OrcaCore.Engine.Durable`, `OrcaCore.Providers.<Name>`. Instrument names use `snake_case`
with `orca.` prefix, e.g. `orca.instances.active`, `orca.commands.duration`.

### OB-021 Required gauge instruments (fleet / pressure)
| Instrument | Type | Attributes | Maps to |
|------------|------|------------|---------|
| `orca.instances.active` | UpDownCounter or ObservableGauge | `mode`, `definition.id`, `definition.version`, `status` | MG-030 |
| `orca.instances.stuck` | ObservableGauge | `mode`, `definition.id` | MG-040 |
| `orca.waits.active` | ObservableGauge | `mode`, `wait.event_name`, `definition.id` | MG-030 |
| `orca.outbox.pending` | ObservableGauge | `state` (`pending`/`retryable`/`claimed`) | DU-052 |
| `orca.stream.events` | ObservableGauge | `provider.name` | DU-052 |
| `orca.checkpoints.count` | ObservableGauge | `provider.name` | DU-052 |
| `orca.checkpoints.lag` | ObservableGauge | `provider.name` | DU-052 (max stream version − checkpoint version) |
| `orca.resource_pool.waiters` | ObservableGauge | `pool.name` | MG-062 |
| `orca.resource_pool.tickets` | ObservableGauge | `pool.name`, `state` (`pending_commit`/`held`/`review_marked`/`ambiguous_held`/`quarantined`) | MG-062/064/065 |
| `orca.resource_pool.reserved_units` | ObservableGauge | `pool.name`, capacity-reserving `state` | MG-062/065 |
| `orca.resource_pool.over_capacity_debt` | ObservableGauge | `pool.name` | MG-064/065 |
| `orca.resource_pool.reconciliation_due` | ObservableGauge | `pool.name` | MG-064 |

Durable hosted inactivity observations follow MG-040 and MG-084. Include the applicable threshold in the corresponding stuck diagnostic without a new metric dimension.

Observable gauges SHOULD be backed by the same host/operator projections used for fleet
statistics, so dashboard numbers match operational answers (AC-312).

### OB-022 Required counter instruments (throughput)
| Instrument | Attributes | When incremented |
|------------|------------|------------------|
| `orca.commands.processed` | `mode`, `command.type`, `definition.id`, `outcome` | After command handling completes |
| `orca.events.applied` | `mode`, `event.type`, `definition.id` | After event applied to aggregate |
| `orca.steps.completed` | `mode`, `definition.id`, `step.path` | Step success |
| `orca.steps.failed` | `mode`, `definition.id`, `step.path`, `error.kind` | Step failure |
| `orca.outbox.dispatched` | `outbox.kind`, `result` (`success`/`retryable`/`permanent`) | After dispatch attempt |
| `orca.resource_pool.reconciliations` | `pool.name`, `result` (`owner_active`/`recovered_release`/`held_ambiguous`/`lease_lost`/`confirmation_release`/`not_confirmable`) | After exact-owner reconciliation or trusted confirmation |
| `orca.lifecycle.events` | `event.name`, `durable` | Lifecycle event recorded |
| `orca.inbox.duplicates` | `mode` | Deduplicated inbound delivery |

### OB-023 Required histogram instruments (latency)
| Instrument | Unit | Attributes |
|------------|------|------------|
| `orca.commands.duration` | `s` | `mode`, `command.type`, `definition.id` |
| `orca.steps.duration` | `s` | `mode`, `definition.id`, `step.path` |
| `orca.provider.commit.duration` | `s` | `provider.name`, `operation` |
| `orca.outbox.dispatch.duration` | `s` | `outbox.kind`, `result` |
| `orca.waits.duration` | `s` | `wait.event_name`, `definition.id` | Time from wait registered to matched |

Histograms SHALL use explicit bucket boundaries documented for dashboard compatibility
(recommended: 5 ms, 10 ms, 25 ms, 50 ms, 100 ms, 250 ms, 500 ms, 1 s, 2.5 s, 5 s, 10 s, 30 s, 60 s, +Inf for engine operations; tune per instrument in catalog).

### OB-024 Metric export cadence
Observable gauges for fleet state SHOULD refresh at least once per scrape interval (default
15 s) via a hosting `BackgroundService` or callback registration, without blocking the
hot execution path.

### OB-025 Exemplars for drill-down
Latency histograms (`orca.commands.duration`, `orca.steps.duration`, `orca.outbox.dispatch.duration`)
SHALL support **exemplars** (trace ID + span ID) when recorded inside an active `Activity`,
enabling dashboard click-through from a latency spike to the causative trace (OB-040).

---

### OB-026 Ephemeral abort and retention observations
An unaccepted provisional-start abort SHALL be classified as internal cleanup, not as an
application-issued termination command. If implementation shares `RequestTerminationAsync`'s
fencing primitive, it SHALL separate that internal origin from `orca.commands.processed` and
command-duration counts for caller-issued termination; sharing code is not evidence that a
caller issued a command. The actual immutable terminal transition can retain its lifecycle
observation, labelled as internal origin in bounded metadata, while later physical settlement
and release are separate facts. Do not claim the fence proves external work stopped.

Automatic terminal retirement SHALL emit best-effort internal `evicted` observation only after
unit removal, without a public archive/delete event. Host-local diagnostics SHALL distinguish
eligible retained terminals, protected active/unsettled units, transiently pinned units and
unaccepted aborted units awaiting physical settlement, including count/age retirements and
cleanup failures. Use bounded reason/origin categories; never instance IDs, start keys or event
IDs as metric labels, and never business payloads by default. These observations add no public
enumeration or management API. Product conformance is gated by AC-542 and the source/consumer
tasks; Markdown/provenance checks alone cannot supply it.

### OB-027 Ephemeral host shutdown observations
The existing orca.lifecycle.events instrument SHALL use origin host-shutdown,
durable=false and fixed names shutdown-incomplete, shutdown-fault,
shutdown-callback-failed and shutdown-abortive-disposal. Observations SHALL be bounded,
best effort and contained; no new instrument/dependency, ID/key/payload/exception
metric labels or public enumeration is added. Closed emits no host cancellation;
only Stopping owns cancellation/producer-seal obligations. After Completed no new
diagnostic dispatch is allowed. Internal provisional abort is not a caller termination.

Incomplete contains only PendingWorkCount and Reason, not stuck-instance identities.
Operator guidance SHALL recommend inspecting existing snapshots/state and existing
stuck-step/lifecycle diagnostics before StopAsync, while Open or Closed, to identify
suspect instances. After Stopping use already captured facts and existing diagnostics;
do not advertise live state queries or a new stop-time instance list. [MG-068, AC-550/554]

## 15.4 Logging requirements

### OB-030 Structured logging only
All OrcaCore log entries SHALL be structured (no string interpolation in log calls).
Hot paths SHALL use source-generated `[LoggerMessage]` partial methods (02 §5). Log levels:

| Level | Use |
|-------|-----|
| `Debug` | Per-command/step detail; sampling-friendly |
| `Information` | State transitions, lifecycle milestones, pump cycle summaries |
| `Warning` | Retryable failures, stuck detection, version mismatch, dedup hits |
| `Error` | Permanent dispatch failure, commit failure, unrecoverable processing error |

### OB-031 Required log categories
Each category SHALL use a stable `EventId` range per assembly (documented in hosting README).

| Category | Example message intent | Key properties |
|----------|------------------------|----------------|
| Command processing | Command accepted/rejected/completed | `orca.command.type`, `orca.instance.id`, `orca.definition.id`, duration_ms, outcome |
| Step execution | Step started/completed/failed | `orca.step.path`, `orca.instance.id`, `orca.step.operation.id`, `orca.step.attempt`, error_summary |
| Wait/timer | Wait registered/matched; timer scheduled/fired | `orca.wait.event_name`, `orca.correlation.id`, fire_at |
| Outbox | Record claimed/dispatched/poisoned | `orca.outbox.record_id`, `orca.outbox.kind`, attempt, exception_type |
| Provider commit | Append/commit succeeded or conflict | `orca.provider.name`, stream_version, expected_version |
| Stuck detection | Instance/step marked stuck | threshold, `orca.step.path` |
| Resource pool | Acquire/release/wait/review mark/reconciliation | `pool.name`, lease_obligation_id, ticket_id, owner generation, action/result, waiters |

Payloads and business state SHALL NOT be logged by default (NF-040). Logs carry **metadata
and error summaries** only; hosts MAY opt in to sanitized payload logging via a dangerous
host flag documented as non-production.

### OB-032 Pump and background service logs
The outbox pump, timer hosted service, and operational sweeps SHALL emit `Information`
summary logs per cycle (records claimed, dispatched, failures, duration_ms) and `Error`
logs with exception detail on permanent failures — enabling log-based alerts when metrics
are unavailable.

---

## 15.5 Correlation: logs ↔ metrics ↔ traces

### OB-040 Trace context propagation
Command processing, provider commits, outbox dispatch, and step execution SHALL run inside
`Activity` spans created from module `ActivitySource` instances. Child activities (commit
within command, dispatch within pump) SHALL nest under the parent.

ActivitySource names mirror meter names: `OrcaCore.Engine.Durable`, etc.

### OB-041 Logs carry trace identifiers
When logging inside an active `Activity`, log scopes SHALL include OpenTelemetry log
correlation fields so backends index logs with traces:

- `trace_id` (32-hex)
- `span_id` (16-hex)
- `trace_flags` when sampled

In .NET this is achieved by enabling `Activity` listener + `ILogger` scope enrichment in
hosting (OTel `AddOpenTelemetry().WithLogging()` with `IncludeFormattedMessage` per host
policy). OrcaCore engines SHALL call `logger.BeginScope` with `orca.instance.id` and
other §OB-011 dimensions on command boundaries.

### OB-042 Shared attribute bag
The same §OB-011 keys used as **metric labels** SHALL appear as **log scopes** and **span
attributes** for a given operation, so a dashboard can:

1. Alert on `orca.outbox.pending{state="retryable"} > N`
2. Filter logs with `orca.outbox.kind` + time range
3. Open trace from histogram exemplar
4. See identical `orca.definition.id` / `orca.instance.id` on all three signals

### OB-043 Metric-to-log navigation contract
For each alertable metric in OB-021/022/023, the dashboard catalog SHALL document a
**correlated log query** (e.g. "pending outbox spike → `EventName=OutboxDispatchFailed` OR
`OutboxRecordPoisoned` with matching `orca.outbox.kind`"). OB-043 is satisfied when the
catalog exists and acceptance test OB-AC-003 passes.

### OB-044 Resource attributes
Hosting OTel setup SHALL set standard resource attributes on all signals:

- `service.name` (host-provided, default `orca-core-host`)
- `service.instance.id` (pod/process id)
- `orca.hosting.profile` (e.g. `sample`, `durable-postgres`)

---

## 15.6 Tracing requirements

### OB-050 Span catalog (minimum)
| Span name | Parent | Key attributes |
|-----------|--------|----------------|
| `orca.command.process` | root or host | `orca.command.type`, `orca.instance.id`, `orca.definition.id` |
| `orca.provider.commit` | command | `orca.provider.name`, `stream_version` |
| `orca.step.execute` | command | `orca.step.path` |
| `orca.outbox.dispatch` | pump cycle | `orca.outbox.kind`, `orca.outbox.record_id` |
| `orca.outbox.pump_cycle` | background | records_claimed, duration |
| `orca.event.apply` | command | `orca.event.type` |

Spans SHALL record exceptions on failure (`ActivityStatusCode.Error`).

Tracing MAY be sampled (head-based or tail-based) in hosting; correctness MUST NOT depend
on traces being exported.

---

## 15.7 Outbox pump observer contract

### OB-060 Observer port
DU-032 and PR-015 require observability hooks on the dispatch pipeline. The durable engine
SHALL expose a public `IOutboxPumpObserver` (or equivalent) with callbacks:

- `OnRecordClaimed(OutboxRecord)`
- `OnDispatchCompleted(OutboxRecord, DispatchResult, TimeSpan duration)`
- `OnDispatchFailed(OutboxRecord, Exception)`
- `OnCycleCompleted(OutboxPumpCycleResult)` — claimed/dispatched/failed counts, duration

The default hosting registration SHALL attach an observer that updates OB-021/022/023
instruments and writes OB-031 outbox logs. Hosts MAY register additional observers.

### OB-061 Retry delay strategy
`IOutboxPumpDelayStrategy` (DU-032/PR-015) remains separate from observer; both SHALL be
registrable in DI. Metrics SHALL include `orca.outbox.retry.delay` histogram when retries
occur.

---

## 15.8 Hosting integration

### OB-070 First-release host-owned SDK wiring
No OrcaCore package SHALL expose `AddOrcaCoreOpenTelemetry(IConfiguration)` or another OTel
registration facade in the first-release manifest. A sample host MAY use standard OTel SDK APIs
to:

1. Register `MeterProvider` listening to all OrcaCore meters (OB-020).
2. Register `TracerProvider` listening to all OrcaCore activity sources (OB-050).
3. Enrich `ILogger` with OTel correlation (OB-041).
4. Register gauge collection hosted service (OB-024).
5. Wire default `IOutboxPumpObserver` (OB-060).

Any configuration keys are owned by that host (example):

```json
{
  "OrcaCore": {
    "OpenTelemetry": {
      "OtlpEndpoint": "http://localhost:4317",
      "EnableConsoleExporter": false,
      "EnablePrometheusExporter": true,
      "TraceSamplingRatio": 0.1
    }
  }
}
```

### OB-071 Sample host
`OrcaCore.SampleHost` SHOULD enable OTel exporters behind a config flag so operators can
run a local dashboard stack (Prometheus + Grafana or OTel Collector) against a reference
configuration.

### OB-072 Dashboard artifact
Hosting docs SHOULD ship `docs/observability/dashboards/orca-core-overview.json` (Grafana)
or equivalent with panels for §OB-012 insights, exemplar-enabled latency charts, and
log links pre-configured for the log backend.

---

## 15.9 Relationship to management API

### OB-080 Statistics parity
Where a host/operator statistics projection returns a value (MG-030/031), the corresponding
observable gauge (OB-021) SHOULD match within one scrape interval. Divergence SHALL be
documented (for example ephemeral memory versus durable projection lag). This does not add a
public v1 `Statistics()` member.

### OB-081 Management API remains authoritative for detail
Telemetry supports **fleet dashboards and alerting**. V1 application handles expose snapshot,
committed root state, active waits, typed output, cancellation request, and termination;
history/lifecycle lists and fleet queries remain host/operator projections. DAG reconstruction
remains on the separate `OrcaCore.Dag` surface (DU-071, JS-010). Dashboards link to host-owned
detail UIs via `orca.instance.id` in exemplars/logs — not embedded in OrcaCore.

Kubernetes/AWS/job telemetry belongs to the companion scheduler and may correlate with OrcaCore
logs/traces through workflow, DAG-node, step-operation, and lease-protection identities. No
Kubernetes/AWS semantic or SDK dependency is introduced into OrcaCore instrumentation.

---

## 15.10 Non-goals

- OrcaCore does not ship a built-in web dashboard (host responsibility).
- Business payload content in logs/traces (NF-040).
- Exactly-once telemetry delivery — drops and sampling are acceptable.
- Replacing lifecycle outbox events with spans (OB-004).

---

## 15.11 Acceptance criteria

These criteria extend document 12; suggested IDs for catalog merge:

- **OB-AC-001** *Metrics emitted* — With host-owned OTel wiring enabled, scraping `orca.instances.active`
  and `orca.outbox.pending` returns non-zero series after starting workflows in integration
  test. [OB-021]
- **OB-AC-002** *Structured command log* — Processing a command produces a log entry with
  `orca.instance.id`, `orca.command.type`, and `trace_id` when tracing is enabled. [OB-031, OB-041]
- **OB-AC-003** *Metric-log correlation* — Given a failed outbox dispatch, filtering logs
  by `orca.outbox.kind` and time window retrieves the error log; the same `orca.instance.id`
  appears on the `orca.outbox.dispatched{result="permanent"}` counter increment. [OB-042, OB-043]
- **OB-AC-004** *Exemplar trace link* — A recorded `orca.commands.duration` exemplar
  references a span whose attributes include `orca.instance.id` for that command. [OB-025, OB-050]
- **OB-AC-005** *Statistics parity* — Host/operator projection counts match
  `orca.instances.active` sums by `status` and `definition.id` for the same fixture. [OB-080, AC-312]
- **OB-AC-006** *Pump observer* — Injecting a test `IOutboxPumpObserver` receives
  `OnDispatchCompleted` for each dispatched outbox record in pump integration test. [OB-060, DU-032]
- **OB-AC-007** *No OTel in product packages* — every first-release OrcaCore package has no
  `OpenTelemetry.*` package reference and emits only through BCL diagnostics. [OB-001]

---

## 15.12 Phasing

| Phase | Deliverable |
|-------|-------------|
| 1 | `ILogger` + `[LoggerMessage]` on command/outbox/commit paths; `IOutboxPumpObserver` |
| 2 | `Meter` instruments OB-021/022; gauge collector hosted service |
| 3 | `ActivitySource` spans OB-050; log scope enrichment |
| 4 | Host-owned standard OTel wiring example; exemplars; sample dashboard JSON |
| 5 | OB-AC test suite; statistics parity hardening |

---

## Provenance

- IOQ-5 resolution: `docs/implementation/00-stack-decisions.md`
- Engineering conventions: `docs/implementation/02-engineering-conventions.md` §5
- Product observability: `docs/specs/09-requirements-management-operations.md` §9.4
- Durable pressure: `docs/specs/06-requirements-durable-execution.md` DU-052
- Outbox hooks: `docs/specs/06-requirements-durable-execution.md` DU-032, `docs/specs/10-provider-model-and-extensibility.md` PR-015
- Review findings: `docs/review/findings/R7-hosting-cross-cutting.md`, `docs/review/findings/R8-dotnet10-csharp-quality.md`
- OpenTelemetry: [Logs data model](https://opentelemetry.io/docs/specs/otel/logs/data-model/), [Metrics exemplars](https://opentelemetry.io/docs/specs/otel/metrics/data-model/#exemplars), [Trace-Log correlation](https://opentelemetry.io/docs/specs/otel/logs/supplementary-guidelines/)

## Issue #16 failure diagnostics

### OB-082 Original exception references are not telemetry payloads

WF-STEP-UNHANDLED already identifies arbitrary business-step exceptions;
WF-LEGACY-LIFECYCLE SHALL not substitute for it. Failure Code is the stable matching
key; ExceptionType is nullable diagnostic text, not protocol identity. Captured
nonblank messages remain verbatim; blank detached messages use CR-014's fallback.
The original exception appears only in the ephemeral output-unavailable wrapper's
InnerException. The engine SHALL not serialize its object graph, stack, Data or
live inner graph into snapshots, provider records, events or diagnostics. Existing
bounded diagnostic identity/provenance policies remain. True aggregates carry
ordered detached causes, and late timeout/cancel losers do not replace the elected
failure. A passive settlement receipt emits no new post-Completed diagnostic and
does not turn retirement-cleanup diagnostics into physical work. See MG-070/071.

## Execution owner evidence

Measure grants, renewals, expired takeovers, stale rejections, lock waits, wake backlog,
control delivery, election, physical return and disposition latency separately. Distinguish
unknown activity from confirmed death. Correlate decisions and dispatches in bounded
diagnostics without payloads or identities in metric dimensions. A lost notification
must be observable without becoming a workflow failure.

### OB-090 Version and delivery pressure

Expose aggregate eligible and deferred backlog, oldest age, capacity failures, retries, poison and independent target disposition by bounded reason and lane. Keep version-specific backlog and exact contract mismatch coordinates available in bounded operator diagnostics. Do not infer global absence from one host's local set. Keep event, instance, version and subscription IDs out of metric labels. Never log business payloads. Distinguish contention and local absence from failed attempts.

### OB-091 Dead-letter evidence

Record an immutable operational audit with trusted actor and time, scope, action, delivery, episode, request identity, expected and resulting revisions, bounded reason and outcome as applicable. Audit denied access and privileged inspection without leaking sensitive data. Exclude payloads and raw exception text from normal results, logs, audit and labels. Report open count, oldest age and outcomes by bounded reason, direction and disposition separately from unsupported-worker and unmatched-event backlog under OB-090.

### OB-092 Protected disposition evidence

Report pending and blocked duties, oldest age, reconciliation attempts, latency and disposition transitions by bounded provider, purpose, reason and result. Distinguish a pending close, inconsistent evidence, outstanding physical invocation and externally uncertain effect. Preserve existing capacity and quarantine observations. Do not charge business, delivery or poison budgets for repair deferrals. Keep high-cardinality identities outside metrics. Restrict exact occurrence, ticket, evidence, dispatch, election, intent and revision correlations to authorized redacted diagnostics. Exclude business payloads, credentials and raw exception text. Audit privileged access, denials and every repair transition with actor, provider time, scope, reason, original and resulting revision and outcome. Retain audit evidence through the governing recovery and retention windows.

## Ordinary execution resources

Distinguish wait reasons, admissions, expired grants, stale or faulted policy results and suspected physical overlap. Use bounded dimensions. Keep occurrence and dispatch identities out of metric labels and redact policy inputs.
