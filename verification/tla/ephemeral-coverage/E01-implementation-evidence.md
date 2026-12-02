# E01 — attempt-election implementation and evidence

Date: 2026-11-27. Status: complete; independently reviewed by Astra 6.2.

Implementation checkpoint: `bbdfae5a98e9f5dcaa97864efd336d1bab38df03`, tree
`000b207e8c3eeef8d0471c49213aa2b5e2f02f22`, on
`codex/ephemeral-tla-coverage-plan`. Master was fetched before work, implementation
review and checkpointing and remained `a8c89472d3f87c550b8489eebdb546d29893562b`.
The model's recorded tracked-diff hash is SHA-256 of empty input. Final closeout
adds this evidence/report, review, ledger/design status and one corrected crosswalk
credit sentence; it changes no executed model, configuration, C# test or production
source. Production engine code is unchanged from master.

## Result and retained evidence

| Check | Actual result |
|---|---|
| Normal TLC Safety | Complete: 7,530 generated, 3,514 distinct, 0 queued; type/reachability plus all five other contract properties pass, deadlock checking enabled |
| Ten ordered witnesses | Each reaches its named target and supplies the configured invariant counterexample |
| Six model mutations | Each supplies exactly its configured property violation; no unrelated/type/parse/resource failure counts |
| Complete ephemeral Release suite | 542 passed, 0 failed, 0 skipped; 65 new expanded rows beyond E00's 477 |
| Credited runtime scope | 81 election rows, including the 54 root/branch/item observation combinations, plus 6 strengthened settlement rows; exact 87 display names retained |
| Inventory/task/corpus guards | 20 passed, 0 failed, 0 skipped on the checkpoint |
| C# StrictGreaterExpiry negative control | Isolated helper `>=` → `>`: exactly 18 equality rows fail (6 wrong successes, 12 wrong failure causes); 36 adjacent before/after controls pass |
| C# WrapperBypassesElection negative control | Isolated unguarded wrapper propagation: both held-timeout fault/cancel rows fail for premature completion |

[E01-evidence.json](E01-evidence.json) records revisions, profile outcomes/counts,
all credited runtime/guard identities, source and test hashes for both C# mutants,
and all 80 retained files' SHA-256/lengths. The [qualification archive](evidence/2026-11-27-E01.zip)
contains complete per-profile module/config/log inputs, the 698-path runner source
manifest, result JSON, positive unit and guard TRXs/logs, both intentional-negative
TRXs/logs and the mutation reproduction script. Downloaded tools, build outputs and
TLC state databases are excluded. The archive's SHA-256 is recorded in the JSON.
SDK 10.0.403 and pinned private Temurin 21.0.9+10 / TLC release v1.7.4 were used on
Windows x64. These are local executions; no hosted CI result is claimed.

## Delivered behavior checks

The [reviewed design](E01-attempt-election-test-design.md) is implemented by
the [small protocol/contract](../ephemeral-attempt-election/README.md), its profiles,
[source/test crosswalk](../ephemeral-attempt-election/crosswalk.md) and compiled
`StepDeadlineElectionTests.Boundaries.cs`. The original fixture is partial; no excluded
legacy suite was re-enabled. Returned and thrown business failures preserve the
original object before deadline; timeout paths preserve their detached selected cause
and expose no abandoned original. Child marker 99 actually contributes to parent
state/output in positive controls. Forbidden downstream/Return/merge counters remain
zero after failed/timed-out observations. Canonical locations and branch/item identities
are asserted. Suppressed-timer equality cannot be rescued by an already fired timer.

Helper schedules distinguish completed wrapper before fallback observation, timer-held
hook with a business loser that can finish, and a business timeout elector that cannot
finish before its own hook returns. WorkCompletionPending keeps the real physical
wrapper unfinished while an expired timer observes a retained result. Backwards UTC
is tested with independently controlled UTC/timer delivery: an early callback after
a two-second rewind requests three seconds against the original absolute deadline.
Settlement cases compare code, message, type text, canonical location, occurrence and
causes before/after the late IOException, while the receipt distinguishes logical
terminal from physical completion.

The independent model oracle derives the first decisive raw gate visit. It rejects
both premature timeout and equality-as-success. During review, witness predicates
were strengthened from state coexistence to actual ordering, publication/cause
authorization was strengthened, and early rearm was restricted to actual remaining
duration. The final search/trace evidence reflects those corrections. No production
defect was established, and E01 includes no runtime repair.

## Bookkeeping and verification limits

The source inventory gains one active file / six Fact-or-Theory declarations, giving
426 physical files / 1,791 declarations and 270 active files / 1,103 declarations.
The fixture, corresponding guard totals and maintained Task 7.20 note agree. The
866-row retired ledger and its independent digest are unchanged. Corpus checking
also exposed the two earlier plan/E00 review records absent from the append-only
catalog; their actual normalized bytes were added without changing those records,
the fixed baseline or the guard's immutability policy. Initial guard failures were
resolved before the final 20/20 run.

This is a manually reviewed finite safety abstraction: one occurrence/attempt,
exclusive business or pre-observation wrapper outcome, three ordered clock regions,
zero/one early and zero/one due invocation, one physical completion and one consumer.
The helper verdict and authorized adapter publication are combined at a documented
observation boundary. Arbitrarily overlapping timer callbacks, backwards clock movement
in TLC, unbounded arrivals, retries, physical-capacity conservation, shutdown, durable
recovery and external effects are outside the model. Backwards UTC has executable
coverage only. No fairness or guaranteed completion/return is assumed. E02 and E03
remain open for retry/capacity and host quiescence. Dedicated CI wiring remains E08.

Reproduce normal checks from the root with a matching .NET SDK:

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/ephemeral-attempt-election -ModuleName EphemeralAttemptElection
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release
dotnet test tests/OrcaCore.DeveloperSurface.Guards -c Release --filter 'FullyQualifiedName~RecoveryCrosswalkInfrastructureGuards|FullyQualifiedName~TaskAccountingGuards|FullyQualifiedName~OpenSpecCorpus'
```

The archived mutation script documents the two single-helper replacements; it uses
a separate detached checkout and restores original source bytes in finally. Its
checkout/output paths identify the actual local run and must be adapted elsewhere.
Intentional negative results remain distinct from passing normal results. Astra's
[independent review](E01-astra-review.md) records the final approval and exact artifact
hashes. Resume E02 only after syncing master and reviewing its own case design.
