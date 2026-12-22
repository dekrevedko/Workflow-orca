# Storage qualification crosswalk

Audit of the [source map](../../../../docs/normative-source-map.md) at the reviewed proposal checkpoint `7a40c883`, before synchronization. Both [PostgreSQL](contracts.md) and [SQL Server](../../optimize-sqlserver-workflow-storage/artifacts/contracts.md) add qualification requirements only. The existing primary owners of `quality-and-verification` are 12 and 11. The additions go to 12. No occurrence of AC-697, AC-698 or either new requirement heading was present in the trees below.

## Reverse occurrence check

Enumerate all tracked files at that checkpoint under `docs/specs` and `openspec/specs`. Count matching lines once per expression, case insensitive. The first column identifies direct storage and timing anchors. The second checks provider and overlap references, including references outside the primary owner list.

1. `AC-69[3-8]|PR-0(?:88|89|90)|NF-030|Ownership timing and qualification|Storage qualification|Workflow optimizations|Independent workflow storage|Indexed work and recovery|Offline format replacement|Server workflow writes isolate unrelated instances|Indexed work selection preserves delivery boundaries|SQL Server format replacement preserves obligations offline|First-release provider ownership and schemas are exact`
2. `PostgreSQL|Npgsql|SQL ?Server|SqlClient|SQLite|PR-0(?:80|84)`

| Source | Direct | Provider | Disposition for these amendments |
|---|---:|---:|---|
| `01-concept-and-goals.md` | 0 | 0 | No matching rule. |
| `02-lessons-from-prior-art.md` | 0 | 0 | No matching rule. |
| `03-domain-model-and-glossary.md` | 0 | 0 | No matching rule. |
| `04-requirements-core-runtime.md` | 0 | 0 | No matching rule. |
| `05-requirements-events-waits-timers.md` | 0 | 0 | No matching rule. |
| `06-requirements-durable-execution.md` | 0 | 0 | No matching rule. |
| `07-requirements-saga.md` | 0 | 0 | No matching rule. |
| `08-requirements-composition.md` | 0 | 0 | No matching rule. |
| `09-requirements-management-operations.md` | 0 | 1 | Dependency on existing legacy validation. |
| `10-provider-model-and-extensibility.md` | 4 | 25 | Owning storage rules. Retain identity, recovery, required overlap and conversion guarantees. |
| `11-non-functional-requirements.md` | 2 | 3 | Owning qualification limits. Explicit exclusion below. |
| `12-acceptance-criteria.md` | 4 | 6 | Acceptance references. Preserve AC-693 through AC-696 and append AC-697 and AC-698. |
| `13-phasing-and-open-questions.md` | 0 | 4 | Dependency on release tiers and deferred providers. No SQLite implementation. |
| `14-driving-scenario-eks-job-scheduler.md` | 0 | 0 | No matching rule. |
| `15-requirements-observability-otel.md` | 0 | 0 | No matching rule. |
| `16-requirements-durable-driver.md` | 0 | 3 | Driver dependency. Preserve recovery and worker reservations. |
| `17-public-authoring-contract.cs` | 0 | 0 | No matching rule. |
| `17-selected-mode-capability-matrix.md` | 0 | 22 | Surface dependency. Same typed options, roles and packages. |
| `18-semantic-appendix.md` | 0 | 0 | No matching rule. |
| `README.md` | 0 | 0 | No matching rule. |
| `developer-facing-surface` | 0 | 8 | Registration and distribution dependencies. |
| `durable-persistence-and-outbox` | 4 | 16 | Owning storage rules. Preserve exact schemas, exclusion, selection and offline replacement. |
| `durable-resume-metadata` | 0 | 1 | Codec qualification dependency. |
| `durable-runtime` | 0 | 1 | Serialized governance dependency. |
| `ephemeral-continuation-ownership` | 0 | 0 | No matching rule. |
| `event-driven-prototype` | 0 | 0 | Historical only. |
| `event-routing-and-waits` | 0 | 0 | No matching rule. |
| `management-and-querying` | 0 | 1 | Stop and owner dependency. |
| `quality-and-verification` | 1 | 9 | Existing qualification owner. Append the two reviewed blocks and all six scenarios. |
| `repository-foundation` | 0 | 16 | Package and dependency boundaries. |
| `runtime-resource-governance` | 0 | 0 | No matching rule. |
| `saga-orchestration` | 0 | 0 | No matching rule. |
| `state-driven-runtime` | 0 | 0 | No matching rule. |
| `structured-fiber-execution` | 0 | 0 | No matching rule. |
| `wait-ownership-model-verification` | 0 | 0 | Additional capability outside the primary table. The ephemeral model excludes durable persistence. |
| `workflow-authoring` | 0 | 0 | No matching rule. |
| `workflow-contracts` | 0 | 0 | No matching rule. |

## Disposition

- The direct pre-adoption matches in 10 (lines 510, 512, 516, 520) and persistence (143, 729, 758, 777) own the existing behavior. Preserve PR-088 and PR-089 for both providers and PR-090 for SQL Server. PR-080 and PR-084 still require demonstrated compatibility for overlap or a drain and fence. Existing verification (950) and 12 (978–981) remain cumulative.
- Exclude 11 (80, 236) from edits. NF-030 retains correctness priority and separate SQL Server promotion review. Ownership timing and qualification retains the 5 s lock and 10 s transaction budgets, independent tighter bounds and comparative recovery, cancellation and fairness checks. Neither change creates a performance guarantee.
- Zero matches do not relax the associated contracts. Preserve Durable execution and DAG replay in 06, events and waits in 05, and all authoring and runtime boundaries including both 17 files. There is no new selector contract, public setting, schema, package or provider tier.
