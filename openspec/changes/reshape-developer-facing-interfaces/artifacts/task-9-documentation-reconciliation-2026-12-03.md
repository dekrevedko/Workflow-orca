# First-release documentation reconciliation

Date: 2026-12-03. The active OpenSpec ledgers and
[production readiness notes](../../../../docs/production-readiness.md)
describe the current candidate. Published package qualification belongs to
its [release record](../../../../docs/releases/0.1.0-preview.3/published-2026-10-29.md).
Earlier dated reviews retain their original text.

| Area | Current authority |
| --- | --- |
| Host composition and samples | The [sample index](../../../../samples/README.md) routes public ephemeral, durable, structured and DAG examples. The [package guide](../../../../docs/packages.md) names the published feed and the local pack path. |
| Management | [Management requirements](../../../../docs/specs/09-requirements-management-operations.md) describe status, state, output and control through instance handles. The state-unavailability amendment covers the period before the first committed state. |
| DAG | The [compiled Section 8 catalog](task-8-10-compiled-acceptance-map.md) covers the 34 criteria. The [progression closeout](../../admit-durable-dag-run-progression/artifacts/task-3-1-final-qualification.md) records the provider and process evidence. The companion deployment results are scoped to the recorded Docker Desktop Kubernetes and PostgreSQL setup. |
| Durable delivery | [Event routing](../../../../docs/specs/05-requirements-events-waits-timers.md) and the [readiness delivery guarantees](../../../../docs/production-readiness.md#delivery-guarantees) cover accepted ingress before a wait, cold activation, start-or-deliver, committed target fanout, and durable Publish. The application dispatcher owns outbound transport and handles duplicate delivery by stable event ID. |
| Time and ownership | The [durable execution requirements](../../../../docs/specs/06-requirements-durable-execution.md) distinguish deadline, attempt and logical operation. Readiness describes logical tickets, held retries, quarantine and trusted stop. The capability matrix defines the host, step, transient, durable and DAG concurrency lifetimes. |
| Registry | [Spec 13.4](../../../../docs/specs/13-phasing-and-open-questions.md#134-future-capability-registry), [the capability matrix](../../../../docs/specs/17-selected-mode-capability-matrix.md), [project guidance](../../../../CLAUDE.md), and the [harmonization record](../../harmonize-downstream-capability-specs/design.md) use the same boundary. Durable Publish and definition-targeted fanout are current. WaitLong and authored Yield are removed. The remaining deferred capability families retain their existing re-entry requirements. |

The capability matrix status header now routes to current release evidence.
Its normative capability rows, API signatures and package boundaries retain
their approved terms. The [phased plan](../../../../docs/implementation/developer-facing-interface-refactor-phased-plan-2026-07-14.md)
routes current progress to the live task ledger. The
[exact status edits](task-9-release-status-edits.json) identify the prose that
earlier document hashes project back to their reviewed form.
