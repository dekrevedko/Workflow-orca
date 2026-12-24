# Proposed canonical amendments

Pending against `5aa87e41`. The provisional numbers avoid the two separate persistence proposals. Check them again on the integration base. The [pending inventory](pending-openspec-provenance-2026-12-24.md) contains two additions. No existing heading or capability purpose changes.

## Runtime

Append [Internal transition checks and application share one decision](../specs/state-driven-runtime/spec.md) with all six scenarios to [state-driven-runtime](../../../specs/state-driven-runtime/spec.md). Preserve the existing explicit lifecycle and aggregate runnability requirements.

Proposed text for [Document 04](../../../../docs/specs/04-requirements-core-runtime.md) follows.

### CR-082 Internal lifecycle decisions

For workflow command eligibility, protected lease reconciliation and outbox attempt settlement, each owning component SHALL declare legal transitions with typed state, signal and required facts. The read-only query and application SHALL agree under identical facts. Only a permitted change may supply a target. Preserve distinct replay, rejection and revalidation behavior. The query SHALL perform no mutation, I/O, clock sampling or effect. It SHALL confer no authority. Application SHALL revalidate current evidence and authority at the existing serialization or transaction boundary. Preserve CR-030 through CR-032 and CR-040 through CR-044, aggregate fiber status, terminal immutability and separately authorized cleanup.

## Verification

Append [Internal lifecycle rules have independent executable transition coverage](../specs/quality-and-verification/spec.md) with all four scenarios to [quality-and-verification](../../../specs/quality-and-verification/spec.md).

Proposed text for [Document 12](../../../../docs/specs/12-acceptance-criteria.md) follows.

- **AC-711** Verify CR-082 using independent state and signal matrices covering distinct and overlapping guards, invalid values, repeated pure checks, current and stale authority, exact next actions, permitted bookkeeping and forbidden effects. Exercise common semantics in Ephemeral and Durable, including aggregate waits, deadlines, cancellation and immutable terminal outcomes. Verify lease evidence and outbox settlement on InMemory, PostgreSQL and SQL Server under takeover, expiry, replay and recovery. Include negative controls for each decision owner and prove no extra store operation or business dispatch.

## Proposed [source map](../../../../docs/normative-source-map.md) entries

| Capability | Proposed owner | Existing boundaries | Evidence |
|---|---|---|---|
| state-driven-runtime | CR-082 in 04 | CR-030 through CR-032 and CR-040 through CR-044 | AC-711, tasks 2.1 through 4.2 |
| quality-and-verification | AC-711 in 12 | CR-082, DU-089, MG-086, PR-012, PR-084 and PR-092 | Tasks 1.3 and 5.1 through 5.2 |

## Retained requirements

Keep the [Durable execution](../../../../docs/specs/06-requirements-durable-execution.md), [management](../../../../docs/specs/09-requirements-management-operations.md), [provider](../../../../docs/specs/10-provider-model-and-extensibility.md) and [persistence](../../../specs/durable-persistence-and-outbox/spec.md) contracts intact. No broadened eligibility, new legal business edge, disabled guard, public API, assembly friendship, serialized format or changed deployment requirement follows from this change. Preserve the [lease confirmation amendment](../../serialize-lease-confirmation-outcomes/artifacts/contracts.md).

After exact approval, adopt the two numbered entries, map, capability additions and post-gate registry atomically under [task 1.2](../tasks.md). Reconcile any concurrent branch changes before regenerating the inventories from the integrated tree. Verify the canonical checkpoint independently before implementation.
