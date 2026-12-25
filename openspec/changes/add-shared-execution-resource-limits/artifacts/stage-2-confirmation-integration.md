# Stage 2 confirmation integration

The integration combines Stage 2 at `a000a43d` and master at `8e4b0326`
([#145](https://github.com/dekrevedko/Workflow-orca/pull/145)). The
[combined OpenSpec checkpoint](combined-openspec-provenance-2026-12-24.md)
accounts for terminal observation, confirmation recovery and resource limits.
The outbox proposal remains independent.

## Which component makes the decision

Before acceptance, [the governance reader](../../../../src/OrcaCore.Durable.Hosting/ResourceLeases/SerializedResourceGovernanceAggregate.Disposition.cs)
can load a quarantined grant just before the parent advances. A newer
authoritative checkpoint requires another read of the decision inputs.
A same-version digest mismatch remains invalid. The reader cannot invent a
grant or accept unverified rollback evidence.

After acceptance, [the recovery driver](../../../../src/OrcaCore.Engine.Durable/Driver/DurableResourceLeaseRecovery.cs)
uses the winning receipt even when the current workflow owner prevents
immediate publication. A later authorized visit can repair the workflow.
A losing caller cannot replace the recorded confirmation ID. The R06
control `PublishLosingCallerId` targets both calls to `PublishAcceptedAsync`.

## Combined runtime evidence

| Scope | Result |
|---|---|
| InMemory, PostgreSQL and SQL Server | Each passed nine confirmation schedules and both owner contention cases with and without caller cancellation. All three parent advances were observed at versions 8 and 13. |
| PostgreSQL cancellation after an oversized envelope | Passed after switching to committed terminal observation. The test still checks the completion time, one cancellation, one terminal event, one park and no failed continuation. |
| PostgreSQL protected transactions | All 25 passed. Verified stop and attested rollback each drained four waves of 16 postings. Unproven rollback held both tickets until verified stop. The unattended workload reconciled both pools and every account. |
| Original loading bays and crane control | Two workers completed all 30 truck workflows with a peak within the two-bay limit. The crane queue passed separately. |

The original workloads ran without injecting a checkpoint delay. The
controlled parent advance proves one sufficient cause of `TokenNotFound`.
It cannot identify the historical interleaving. The protected business
workloads use PostgreSQL. Provider confirmation checks on SQL Server do
not provide SQL Server business workload qualification.

## Verification of the integration

The Release build passed without warnings. OpenSpec 2.4.0 passed all 67
items in strict mode. All 330 infrastructure checks passed on the rerun
with the twelve-package feed. The acceptance ledger passed 21 tests, the
local resource suite passed ten and all three #126 isolation cases passed.

The six ordinary provider checks covered atomic dispatch, bank replay and
contention on both stores. Each contention run completed 64 postings with
72 entries, eight rollbacks, peak four, no duplicate submissions and no
remaining waits. PostgreSQL charged 72 starts. SQL Server charged 73 with
one authorization withdrawn before entry. These runs do not establish the
cause of the [earlier second entry](second-entry-investigation.md).

The clean R06 runtime run targets merge `3f261aaf` (tree
`88ebbb6d19564e540fb1deb127e5d6f10e9eaa76`). It passed ten cases per
provider and six database process schedules. Each database had two actual winner
process kills and one run where the winner remained alive. The nine protocol cases per
provider overlap the earlier results. The two owner contention cases per
provider were run separately. A targeted mutation of both accepted receipt
paths to publish the losing caller ID failed at
`R06.WinnerReceiptOwnsTombstone`. The original and restored InMemory
`PartialConfirmerRace` both passed. This was a single mutation control.

## Reproduction

Use .NET 10, Docker and OpenSpec 2.4.0. Run the R06 command from a clean
commit and choose a fresh output directory.

```powershell
$filter = 'FullyQualifiedName~ResourceConfirmation_Protocol|FullyQualifiedName~ConfirmationOwnership_RepairSurvivesCallerLoss'
dotnet test tests/OrcaCore.ProviderCertification -c Release --filter $filter
dotnet test tests/OrcaCore.Providers.PostgreSql.Tests -c Release --filter "$filter|FullyQualifiedName~OversizedEnvelope_Parks"
dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Release --filter $filter
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter 'FullyQualifiedName~ProtectedTransactionTests|FullyQualifiedName~LoadingBaysStayUsableWithTwoWorkers|FullyQualifiedName~CraneCapacityHoldsForAQueueOfLifts'
openspec validate --all --strict --no-interactive
python -B scripts/verification/check_resource_inputs.py
python -B scripts/verification/test_resource_confirmation_qualification.py --lane Runtime --output "$env:TEMP/r06-$([guid]::NewGuid())"
```

The [ordinary posting checks](second-entry-investigation.md) retain separate
assertions. The first integration guard run caught a fixed 30-second wait
in their startup barrier. It now waits for the fourth body with step and
workload cancellation. The same run also read superseded document hashes
while three requirement bodies were shortened for strict validation.
The integration does not close #77 or the outstanding qualification tasks.
