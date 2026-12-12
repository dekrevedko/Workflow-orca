# Recovery implementation plan

Proposed on 2026-12-12 against master at `461d5ed2`. Start with the timer regression.
Use each linked task list to record progress. Review scope against the current integration
base before implementation. These proposals do not change the [1.0 release gates](../v1-acceptance-checklist.md).

| Order | Change | First action | Completion evidence |
| --- | --- | --- | --- |
| 1 | [Output timer regression](../../openspec/changes/verify-durable-output-timer-isolation/proposal.md) | [Control callback delivery](../../openspec/changes/verify-durable-output-timer-isolation/tasks.md) | Old callback is inert, real completion succeeds and resources are released |
| 2 | [OpenSpec history](../../openspec/changes/reconcile-openspec-change-history/proposal.md) | [Map five archival candidates to evidence](../../openspec/changes/reconcile-openspec-change-history/tasks.md) | Reviewed moves, working references, preserved canonical behavior and verified provenance |
| 3 | [SQLite provider](../../openspec/changes/add-sqlite-durable-provider/proposal.md) | [Refresh provider and package contracts](../../openspec/changes/add-sqlite-durable-provider/tasks.md) | Certified single-owner real-file workflows and DAGs, restart, failure and package evidence |
| 4 | [Performance and contention](../../openspec/changes/qualify-runtime-performance-and-contention/proposal.md) | [Reuse existing studies and freeze workloads](../../openspec/changes/qualify-runtime-performance-and-contention/tasks.md) | Comparable sustained-load and retry results with failures and deployment limits |

## Dependencies

The existing provider measurements can proceed alongside SQLite design. Run the SQLite
profile when a real-file candidate is available and reuse those results for SQLite task 7.4.
Keep production retry defaults until a separate decision evaluates the tradeoffs.
Keep the current first-usable wake rule and bounded observer admission.

Recompute the OpenSpec checkpoint on integration if another branch changes it. Preserve
other branches' requirements and pending operations. Never resolve overlapping records
by taking either fixture wholesale.

## Planning baseline

The [provenance fixture](../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/openspec-provenance-checkpoint.json)
at proposal time records 295 rows, 77,848 bytes and SHA-256
`8ff31069df8c2540b5e23fe60d8034d542c3f762067861199eea462bf3bbc32e`.
The four proposals add 16 requirements outside canonical specs. Removing those rows
reproduces the original 279-row digest. The existing pending operation is unchanged.

| Capability | Pending operations | Owning change | Task |
| --- | ---: | --- | --- |
| durable-persistence-and-outbox | 1 | verify-dag-execution-contract | 5.1 |

Semantic approval eligibility remains false. The SQLite [earlier drafts](../../openspec/changes/add-sqlite-durable-provider/artifacts/2026-10-29/README.md)
are retained as comparison material. No package, release, implementation or archival action
is activated by completing the planning artifacts.

## Original OpenSpec compatibility findings

See the [2.4 migration](openspec-2-4-migration.md) for the subsequent fixes and validation instructions.

At the planning checkpoint, both the [installed-package workflow](../../.github/workflows/resource-installed.yml)
and [R08 verification](../../scripts/verification/test_resource_area_closeout.py) checked the exact CLI version.
The 1.6.0 strict check passed 44/44 on master and 48/48 with these proposals.

An isolated 2.4.0 trial failed the same 37 existing items on both trees. All four new
changes passed. The trial reported 17 errors across eight older changes where a
modification omits scenarios now present in the canonical requirement. During historical
reconciliation, distinguish superseded changes from genuine omissions before attempting
any sync. Preserve later scenarios and reviewed history. Recheck the full corpus, CI
version checks and [skill migration](https://github.com/Fission-AI/OpenSpec/releases/tag/v2.0.0)
before upgrading. A CLI migration is outside these four proposals.
