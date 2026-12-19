# Issue recheck and test restoration

The [issue list and results](issue-checks.json) cover all 65 GitHub issues returned on December 19, 2026, including 57 open and eight closed. No issue states were changed. The [initial investigation](../../../../docs/releases/1.0.0-rc.2/claims/architecture-review.md) assigns historical causes. This recheck tests the combined implementation at `1603a4e3`.

## Current integration coverage

All **141** integration cases passed with two xUnit threads, including 126 cases whose names identify 55 reports. That includes the [54 earlier reports](issue-coverage.md) and [#136](https://github.com/dekrevedko/Workflow-orca/issues/136). Numbers 121 and 131 are pull requests. Count each input once. An issue with a passing case can still have untested histories.

The new [busy deadline test](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface/BusyDeadlineAdmissionTests.cs) holds back the periodic sweep and crosses the three-second workflow deadline during an admitted body. At the reported revision `c5adfd01`, it observed 128 body entries instead of one. The same schedule passed at the PR #74 head `065cf1f4` and on the new owner implementation. The original fix predates this change.

Two [multi-host cases](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface/ColdRecoveryTests.cs) now exercise the supported public surface. INT-MN-001 races delivery to one wait on two hosts. INT-MN-015 replaces the host and completes the original durable wait. Both passed. The current #107 fixture creates the stale projection through isolated test setup because the public store now rejects that overwrite.

## The other ten reports

| Issues | Coverage and limits |
|---|---|
| #1, #2, #16 | The 721 passing Ephemeral cases include retention and start binding, host stop and drain, original exception and per-instance physical settlement tests. |
| #3, #13 | [Ephemeral native support](../../../../docs/ephemeral-native-support.md) remains platform-specific. The Windows preflight cannot certify a supported release host. |
| #20 | The restored [definitionless replacement-host journey](surface-review.md) passed in the 89-case behavior suite and ten fresh repetitions. Replacements share one persisted partition and the setup preserves the native start store. |
| #76, #77 | Four original-budget invoice runs below. These exercise live scheduling and ledger contention. [Separate process tests](process-matrix.md) exercise actual worker loss. |
| #78 | [Fixed value codec](../../../../tests/OrcaCore.Core.Tests/Serialization/FixedWorkflowValueCodecCollectionTests.cs) checks malformed UTF-16 without collapsing valid input identities. |
| #79 | [Durable start facade](../../../../tests/OrcaCore.Engine.Durable.Tests/Facade/DurableStartIdempotencyFacadeTests.cs) and [PostgreSQL envelope tests](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlEnvelopeLimitTests.cs) cover an oversized first checkpoint, parked work and preserved start binding. |

## Repeating #76 and #77

The [reproduction script](../../../../eng/qualification/InstanceOwnership/invoice_recovery.py) retrieves the [original sample and driver](https://github.com/dekrevedko/Workflow-orca/tree/76fa666dd80801afac6cfce0fce7ffb1ebf63988/eng/qualification/BusinessWorkflows) from local Git. Run with Python 3.11 or later, PowerShell 7, Docker and the SDK in `global.json`. Each evidence directory must be new. The local feed includes `build.json` with its source revision and the validated package manifest. The SHA-256 of each restored product archive must match the feed.

```powershell
$pilot = 'eng/qualification/InstanceOwnership/invoice_recovery.py'
python $pilot $feed "$evidence/one-host" --hosts 1
python $pilot $feed "$evidence/two-hosts" --hosts 2
```

The Windows runs used PostgreSQL 17.10 and .NET 10. Four invoices started concurrently per batch, eight batches per run. The first invoice in each batch required a second lookup attempt with a 40 ms backoff. The five-second attempt deadline, three-minute watchdog, two ledger units, four paths per instance and eight concurrent DAG nodes were unchanged. The two-host case shared one database, partition, graph identity and receipt sink across two independent .NET hosts in one process. One host admitted the invoices. Neither host was killed. Only host wiring and pre-disposal observation were adapted.

| Run | Published | Retried | Queued | Confirmed / released | Longest batch |
|---|---:|---:|---:|---:|---:|
| #76 first | 32 | 8 | 1 | 32 / 32 | 42.1 s |
| #76 scripted replay | 32 | 8 | 2 | 32 / 32 | 43.0 s |
| #77 first | 32 | 8 | 4 | 32 / 32 | 40.0 s |
| #77 scripted replay | 32 | 8 | 0 | 32 / 32 | 40.0 s |

The first two-host run logged a transient node readiness warning. All 96 child workflows completed and every observed outbox row was dispatched. Each run had 97 checksum-verified ledger records and drained all waiters and tickets. The script also rejected a truncated release history, duplicate sequence and damaged checksum. The second two-host run had no queued ledger requests, so its evidence of contention is weaker. These are bounded runs. They do not reproduce a 12-hour soak or establish that scheduling under all loads is safe.

## Which tests were disabled

* Twelve opt-in recovery schedules had no CI invocation. Commit `1b0bc599` wires them into the DAG child join and late protected step workflows. The paired trigger updates also cover child start cancellation, durable step outcomes and lease confirmation. Separate process entry points still require a controller to supply the database, phase and identity.
* A build outside the solution originally lost the DAG process locator and four captured D01 files. Commit `3d1b2f22` uses the referenced probe in the same output and copies those four exact fixtures. A fresh relocated build passed all five diamond tests on each provider, six additional PostgreSQL cases and all four legacy JSON inputs.
* The [declaration inventory](../../../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/section-07-r-declaration-crosswalk.json) distinguishes 1,558 active declarations from 688 compile-excluded declarations across 131 files. Those are source declarations and may expand to several test rows. Removing the historical exclusions in a scratch copy yielded 264 compiler errors. The retired sources still target superseded APIs. Keep their recorded dispositions and port applicable behaviors to current tests individually. None of the 688 was counted as a pass.
* The [concurrency controls](control-review.md) distinguish native schedules, strict rewritten execution, unsupported calls and unresolved post-commit observations. The [CI record](ci-qualification.md) separates current expected results from historical evidence.
