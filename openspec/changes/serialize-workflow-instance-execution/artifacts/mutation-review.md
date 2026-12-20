# Recovery mutation and continuation checks

These Windows runs used .NET SDK 10.0.403, Lean 4.36.0 and a two-processor .NET build limit. Each fault ran in a disposable copy or in an isolated MSBuild compilation. No fault changed the production checkout or the historical D03 expectations. The SHA-256 values identify local reports and logs. Machine-specific paths and container IDs can change those hashes on repeat runs.

## Deadline and provider controls

The original Lean mutation runner referred to three retired comparisons. Before the controls could run, the intact policy comparison also failed to find a terminal event. [PolicyChecks](../../../../verification/engines/PolicyProperties/PolicyChecks.cs) now registers one clock as both the step's clock and the provider's `TimeProvider`. The existing single terminal event, retry identity, state and redispatch assertions remain in force.

At `71e7deb3` plus the [runner](../../../../verification/lean/Invoke-RecoveryMutations.ps1) and policy edits committed in `23fa8f3b`, the intact differential passed 100 histories. All 72 structured trials matched Lean and 120 generated histories passed on each of two seeds. The runner detected all six mutations with exit 1 at the intended check. The results JSON SHA-256 is `ce3bce445b142db28f97f2daa79e75bc90e9684aaedcfff7c5c27d06bbf82c50`.

| Fault | First distinguishing observation |
| --- | --- |
| Accept a stale stream version | Append at head 1 should have conflicted. |
| Drop the transactional outbox effect | The accepted prefix at version 2 lacked the expected record. |
| Substitute the stored attempt on release | The old release applied to its replacement. |
| Require time strictly past lease expiry | The equal-time claim failed to return attempt 2. |
| Exclude a timer exactly due | No timer was claimed at its scheduled instant. |
| Treat equality as timely at selection and commit | The first, successful root body at offset 0 produced `0,1,1` in place of Lean's `1,1,0` for terminal code, attempt count and state. |

**The deadline fault needs both sites for the full workflow.** Either the [selector](../../../../src/OrcaCore.Engine.Durable/Driver/DurablePolicyWinnerSelector.cs) or the [commit check](../../../../src/OrcaCore.Provider.Abstractions/InstanceAuthority.cs) independently rejected an equal-time return. Changing either comparison alone passed 72 structured trials and 120 generated cases. A separate scratch witness used the exact selector-only and intact assemblies. It began `ObserveAsync` before the deadline, moved the clock inside the callback and inspected `WaitForResultAsync` and the timeout callback count. Both runs accepted at −1 tick and timed out once at +1 tick. At equality the intact selector timed out once and the mutant accepted without a timeout. The paired control changed only those two equality comparisons.

## D03 continuation controls

The previous [control runner](../../../../verification/tla/durable-coverage/probes/D03/RunSourceControls.py) stopped at a changed contributing source. [Current source validation](../../../../verification/tla/durable-coverage/probes/ownership_inventory.py) checks the reviewed predecessor and replacement digests and includes the new owner helper. The successor inventory SHA-256 was `1b1f16a31bd6845d93132b24103656953bcfa01388ae37566148518c33803dea`. The test names and filters remain frozen. The control checkout was `a4c7344e` with the runner from `23fa8f3b` invoked externally. Both intact runs passed 26/26. The seven negative runs failed exactly 13 rows and passed the other 151. Each failure had the required test identity, assertion and stack owner. Every mutation patch reverse-checked and the checkout was clean after restoration. The control report SHA-256 is `83bb1d50bb1487f4fd2a2c87ca5f26bcb42e2c066f6a5df9c060492d16c7a7fa`.

| Fault | Required failure set | Failed / total |
| --- | --- | ---: |
| Adopt the latest failure position | ChangedPositionPark, ChangedPositionBackoff, ChangedTailTimer | 3/26 |
| Omit acknowledgement of committed progress | OwnProgressFailure, SamePositionBookkeeping, StaleSuccessReset | 3/26 |
| Count refused dispositions | Takeover, ExpiredWithoutReclaim | 2/26 |
| Remove the attempt identity comparison from the shared claim check | InMemory retry and release before replacement dispatch | 2/8 |
| Skip reload and inspect only part of a mixed suffix | ChangedTailTimer | 1/26 |
| Reset without checking the observed stream version | StaleSuccessResetSameCheckpoint | 1/26 |
| Never reset a positively observed position | SamePositionBookkeeping | 1/26 |

The stale count control now catches an expired lease before reassignment. It counts two processed claims when just one mark applied. The timer schedule in the mixed suffix follows the checkpoint. The [loader](../../../../src/OrcaCore.Engine.Durable/Execution/DurableAggregateLoader.cs) flags that history for reload. Disabling only the reload condition passed 26/26 because the [pump](../../../../src/OrcaCore.Engine.Durable/Driver/DurableContinuationPump.cs) still checks the whole suffix. Changing `All` to `Any` alone also passed 26/26. Combining the two changes charged a delayed fault to the later position and failed the required assertion.

The [runtime runner](../../../../scripts/verification/Invoke-DurableContinuationRuntimeQualification.ps1) passed 96/96 on a clean `a4c7344e` checkout. The exact 26 InMemory and Fake, 20 PostgreSQL, 20 SQL Server and 30 recovery/coherent-load identities had no extra or skipped rows. Its report SHA-256 is `fd5cab5c89f120ac4dbb6ddaffd021aa6abe7bac63811d1afa3ec46e02e76c1d`.

## Commit recovery

On a clean `23fa8f3b` checkout, [traceability](../../../../verification/lean/Test-Traceability.ps1) resolved 53 evidence rows and 134 audited theorem declarations. `lake build dagcheck` completed all 41 jobs. [Invoke-DurableChecks](../../../../verification/lean/Invoke-DurableChecks.ps1) ran seeds 12345 and 971 with gamma values 67891 and 31729 respectively. The two runs passed 1,000 storage histories, 240 policy histories and 1,000 checkpoint histories. Each also ran the 72 structured deadline cases. Wrong group anchor, deadline outcome and checkpoint identity mismatches were all detected and shrank. The log SHA-256 is `7ada67e507c19456f7c6256ec685341918065b73143ce91fd99315be4b1e8487`.

At `71e7deb3` the original [takeover check](../../../../verification/engines/CommitRecovery/Takeover.cs) failed in memory at line 96 when the second claim sequence was empty. Advancing only the request timestamp left the provider lease live. The caller timestamp now stays fixed. Provider time advances at the child claim, early check, exact expiry, retry and terminal recheck on isolated stores. The subsequent stream races use fresh provider clocks.

The default Release commands ran serially at `23fa8f3b` with the unmodified 12-minute timeout per store. Each covered both terminal outcomes of a three-generation claim, rollback and simulated lost reply with a single outbox record, and six two-driver schedules. For each of three visits, each driver won once. Every schedule had one committed visit and one conflict.

The two relational providers each ran 21 additional restart cases. At each expected stream version 1 through 7, the journal and checkpoint recovered the old prefix after interruption before submission and during an uncommitted transaction. Both recovered the new prefix after interruption between commit and acknowledgement. The counts below are exact, distinct console witnesses checked after a successful process exit.

| Store | Witnesses | Log SHA-256 |
| --- | ---: | --- |
| InMemory | 10/10 | `83907b4fbd8a509a46711c8e5d1bd35f7f540ce11ce3d7f531b194ead881d6ed` |
| PostgreSQL `postgres:17-alpine` | 31/31 | `f96da7660bc7769629e92359ad7975e1de2a4950c9f7293ba7ec917d17c68653` |
| SQL Server `mcr.microsoft.com/mssql/server:2022-latest` | 31/31 | `dfdfccc315fa60b290dd8bcb0b0c7c182981ad502275eea1e55273f672c44826` |

The [commit recovery harness](../../../../verification/engines/CommitRecovery/README.md) isolates raw stream-version conflicts on unmanaged streams. Its event-store proxy excludes managed grant arbitration. The takeover checks cover outbox claims. These results do not certify multi-host grant exclusion, hosted CI execution, exhaustive schedules or exactly-once external effects.

## Repeating these checks

From a clean repository root, invoke `./scripts/verification/Invoke-DurableContinuationRuntimeQualification.ps1 -OutputDirectory <fresh-output>`. Invoke `python verification/tla/durable-coverage/probes/D03/RunSourceControls.py --worktree <second-clean-checkout> --output <another-fresh-output>` to run each fault in a separate checkout and verify restoration.

Under `verification/lean`, run `lake build dagcheck`, `./Test-Traceability.ps1`, `./Invoke-RecoveryMutations.ps1 -ScratchRoot <scratch>` and `./Invoke-DurableChecks.ps1`. Follow the commit recovery harness commands above for the three stores. Docker with Linux containers is required for the two relational providers.
