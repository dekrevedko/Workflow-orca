# Outbox target investigation

## Observed behavior

Source [5aa87e41](https://github.com/dekrevedko/Workflow-orca/tree/5aa87e415e259750fd764127ad415091f68cbfff) contains no changes to these provider settlement implementations relative to master at 819ba150. I applied the [test-only patch](reproduce.patch) in an isolated source export and ran one publication fixture per store with .NET 10 Release and disposable database containers. The tests are characterization probes. A passing process means the measurements completed.

The 84 cases cover four record shapes, seven targets and three providers. Each row starts with a fresh ID and a live claim. The probe reads back the first result, attempts to mark the same attempt dispatched, then checks one subsequent claim. The test does not contact an external sink. No production data was sampled.

| Record | InMemory | PostgreSQL | SQL Server |
|---|---|---|---|
| Ordinary kind `probe` | Accepted all four | Accepted all four | Accepted all four |
| Workflow event without identity | Accepted all four | Refused all four | Accepted all four |
| Typed event after send entry | Refused all four | Refused all four | Refused all four |
| Typed event before entry | Refused all four | Refused all four | Refused all four |

“Four” means `Claimed`, `Pending`, `999` and `-1`. Raw measurements are available for [InMemory](InMemory.tsv), [PostgreSQL](PostgreSql.tsv) and [SQL Server](SqlServer.tsv).

Of the 48 invalid requests under the proposed contract, **20 returned true**. Ten persisted an undefined value. The subsequent dispatch mark failed and the next claim omitted those records. Five accepted `Pending` and reissued attempt 2. Five accepted `Claimed` and then accepted a second mark on the original handle. That is two successful calls, without evidence of two external sends.

All 36 valid-target controls matched across providers by shape. Unentered typed requests refused all three. Entered typed `Retryable` requests reached poison with the fixture's failure limit of one. Ordinary retry became claimable again. A request for a valid target is still subject to the current claim and event rules.

## Why the results differ

- [IWorkflowOutboxStore](../../../../src/OrcaCore.Provider.Abstractions/ProviderPorts.cs) uses the complete storage enum as a requested outcome. Positive attempt matching cannot validate an outcome.
- [InMemory](../../../../src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.cs) and the [SQL Server engine](../../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStateEngine.cs) put the allowed-target check inside the typed-event condition. Other writes reach a general state assignment. The [test store](../../../../tests/OrcaCore.TestSupport/Providers/FakeWorkflowEventStore.cs) also directly assigns a state.
- [PostgreSQL publication settlement](../../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.RecoveryOutbox.cs) checks permitted outcomes independently of entry proof. The [ordinary SQL path](../../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.cs) binds the requested value as text and checks the current handle and expiry without restricting the destination.
- [Shared claim selection](../../../../src/OrcaCore.Provider.Abstractions/OutboxStoreRules.cs) and PostgreSQL eligibility include pending, retryable and expired or retired claimed rows. An unknown value has no normal route back into dispatch. A single missed claim alone would not establish this conclusion.
- The built-in external, continuation and DAG pump calls examined request only standard outcomes. These observations demonstrate a direct provider-port defect. They do not establish a production incident, a cause of #77, or a count of affected installations.

## Reproduction

Run [the PowerShell harness](reproduce.ps1) from the worktree with Git, tar, .NET 10 and Docker available. Use an unused scratch path. The harness exports the pinned revision, applies only the probe and saves one TSV per provider.

~~~powershell
$change = 'openspec/changes/validate-outbox-settlement-targets'
pwsh -File "$change/artifacts/reproduce.ps1" -Output C:/codex_scratch/workflow-orca/outbox-settlement/repeat
~~~

This baseline covers immediate reads, follow-up settlement and claim selection. Operator inventory, post-lock expiry, interrupted replies, legacy data after restart, legal production record kinds and full transactional side effects still require the [implementation tests](../tasks.md).
