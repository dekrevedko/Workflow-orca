# CI qualification for single-owner execution

The local checks used clean, isolated Windows checkouts, .NET SDK 10.0.403 and Git line-ending conversion disabled. Each result below identifies its source revision. These runs do not certify the hosted CI service, explicit process scenarios, or a release.

## Inventory changes

- The [Hosting runner](../../../../scripts/verification/Invoke-OrdinaryHostingQualification.ps1) keeps [D07's reviewed names and source list](../../../../verification/tla/durable-coverage/probes/D07/expected-HostingOrdinary.json) intact. The [ownership successor](../../../../verification/tla/durable-coverage/probes/D07/hosting-ownership-successor.json) pairs 15 original file digests with their replacements and adds five files. All 70 inputs are checked. The same 177 ordinary cases remain split into 167 without Docker and 10 with Docker. Two new explicit methods each have `Killed` and `LateReturn` rows. All 25 explicit methods and 64 rows stay outside the ordinary run.
- The [runtime runner](../../../../scripts/verification/Invoke-EphemeralRuntimeQualification.ps1) verifies [E07](../../../../verification/tla/ephemeral-coverage/E07-evidence.json), the [two D07 Core renames](../../../../verification/tla/durable-coverage/probes/D07/core-name-successor.json) and both RC2 pairs first. The [ownership successor](../../../../verification/tla/ephemeral-coverage/ownership-name-successor.json) then adds 28 Ephemeral and 14 Core rows. It checks ordinal names, unique counts, predecessor and final digests. No old row was removed. The wrappers require all expected identities exactly once, successful native status, matching counters and zero skipped or additional rows.
- The [cancellation controls](../../../../verification/tla/durable-coverage/probes/D07/RunCancellationAuthorityControls.py) now target the selected callback and the corresponding dispatch or result decision together. Terminal precedence uses the shared decision call. Every negative run requires the exact intended failure in the non-host row, its expected assertion owner and a passing host companion. The runner retains reversible patches, checks restoration byte for byte and repeats the unmodified pair after the mutations.

## Before and after

At `997002e1` the previous Hosting wrapper rejected `DagChildRecoveryTests.ChildStartOverlap.cs`. Running the old filter directly produced 159 passed, eight failed governance rows and four extra `NotExecuted` rows matching the new explicit methods. After the scoped fixture correction the same 167 ordinary identities all passed with the updated exclusions. The old first cancellation mutation still passed both rows because other checks preserved cancellation. The revised runner detects each intended failure.

At `f58b3098`, the runtime checks passed their full Ephemeral and Core inventories. Two developer-surface checks correctly stopped the run. They found 678 physical test sources against 652 listed and eight changed source digests. The other 45 selected guards passed. The [surface review](surface-review.md) records the inventory, provenance and executable behavior checks.

An intermediate run at `bac219f7` timed out after 20 minutes in the guards and received no credit. The successful retry used a new checkout at `21c93515` with MSBuild node reuse, CLI build servers and shared compilation disabled. The exact test filters and native timeouts stayed unchanged.

Use a clean checkout at each source revision and a fresh path for each output.

```powershell
./scripts/verification/Invoke-OrdinaryHostingQualification.ps1 -Lane NonDocker -CollectCoverage -OutputDirectory .codex-run/owner/hosting
dotnet build tests/OrcaCore.Hosting.Tests -c Release -m:2 -warnaserror --nologo
./scripts/verification/Invoke-OrdinaryHostingQualification.ps1 -Lane All -NoBuild -OutputDirectory .codex-run/owner/hosting-all
$env:DOTNET_PROCESSOR_COUNT = '2'
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:UseSharedCompilation = 'false'
./scripts/verification/Test-EphemeralQualification.ps1 -OutputDirectory .codex-run/owner/validator
./scripts/verification/Test-EphemeralWorkflowCoverage.ps1 -OutputDirectory .codex-run/owner/routing
./scripts/verification/Invoke-EphemeralRuntimeQualification.ps1 -OutputDirectory .codex-run/owner/runtime
python verification/tla/durable-coverage/probes/D07/RunCancellationAuthorityControls.py --output .codex-run/owner/cancellation
```

| Check | Result |
| --- | --- |
| Hosting without Docker, Release, coverage at `f58b3098` | 167/167 passed, zero skipped or extra. TRX SHA-256 `3b16f9a456fc27aaeea5164ce54f83cafc351129bdf38deedfc537ff4446f502`. |
| Hosting with both lanes at `c2ee4409` | 177/177 passed, including all 10 database cases. No skipped or extra rows. TRX SHA-256 `56a93162172004f2b32ab7bee339450d39133b5b7ca7a04db5e9b86f9ac4b626`. |
| Validator and routing at `21c93515` | 49 validator checks passed. Both workflow event filters covered 1,135 paths. All 12 routing mutations were rejected, including removal of both matching projection globs from either event. |
| Runtime inventory at `21c93515` | 721/721 Ephemeral, 424/424 Core and 47/47 guards passed. No skipped or extra rows. Release build completed with zero warnings or errors. |
| Cancellation controls at `f58b3098` and `21c93515` | Both unmodified rows passed before and after all four mutations. Each mutation failed exactly one row for the intended reason and passed the companion row. |

| TRX at `21c93515` | SHA-256 |
| --- | --- |
| Ephemeral | `ea5ac540c38637c060daae37920ddca6d55df1beb97737b77750c4a70fb81d0e` |
| Core | `2f8c4399c52cb19cf89c1da1cd95ea894f3ed7cc0e1d8cbac44789a82cca4da4` |
| Guards | `55d41246df4fb3a0f9909f4f311b3bf0057bcdb54a3b526f8e7b0b4f4540ecfa` |

The cancellation controls exposed, in order, a following-step call, an available output, a failed workflow instead of cancellation, and an invalid cancel attempt after termination. The control report at `21c93515` has SHA-256 `e4d9a4f105a86e593765746bc773a2984caa1715d62976569404a45d197a3891`.

In an additional disposable checkout, isolated runs of the projection validation blocks rejected nine one-file changes. These covered both successors, the three historical authorities, the scoped governance fixture, the new hosted activity fixture, the grant helper and the fake event store. Each file was restored and the original validation blocks passed again.

The Hosting result predates the SQL Server compare-and-swap optimization in `1603a4e3`. Later provider and explicit-case CI changes fall outside the revision tested here. The [child-start cancellation notes](../../../../verification/tla/dag-child-start-cancellation/README.md) describe the successor wake and the [step-outcome notes](../../../../verification/tla/durable-step-outcome/README.md) distinguish retry reservation from dispatch admission. Each preserves the limits of its earlier process evidence.
