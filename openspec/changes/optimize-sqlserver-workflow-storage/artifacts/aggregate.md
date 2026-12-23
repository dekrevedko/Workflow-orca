# Aggregate reservation, initialization and locked read

**Reject.** The first timing comparison cleared the trip threshold but the candidate failed a required concurrency control. No retries, timeout adjustments or changes to the expected native result are permitted to make it pass.

The patch keeps the separate shared pin, then asks for the transaction-owned aggregate resource before any insert. READCOMMITTEDLOCK and FORCESEEK check a missing instance, with an explicit creation bit set only after insertion. The locked read carries incarnation and payload. The original decoder still rejects a pre-existing null, a damaged binding or a different store. Initialization, post-wait time, monotonic observations and final save remain separate. PostgreSQL is excluded from the combined statement.

## Failure reproduction

Apply the patch only in a disposable export and run SqlServerStorageReservationTests, SqlServerStartIsolationTests, SqlServerDagCreationRaceTests, SqlServerAdmissionTests and SqlServerProviderResponseFaultTests with the Release filter. On this build 27 passed and one failed. The [alias barrier](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerStorageReservationTests.cs#L32) holds the same physical aggregate under a schema alias, after checking that unrelated keys and schemas can progress. Instead of the required 51000 transaction lock failure, the combined read raised SqlException −2 after five seconds. The stock-only first preflight returned 51000. Restoring stock and rebuilding the alias test passed again, 1/1.

The application lock waits up to 5,000 ms and must report a negative result before guarded work. The combined command starts its own five-second clock before the server starts waiting. Its client timeout can win the race. Extending it also extends the locked read budget. Splitting reservation back out would save only one of the two removed commands on each of 14 visits, under 6% of about 245 trips. Preserve both original deadlines and the typed failure path. The scheduled reverse-order run is retained for diagnostic comparison only.

## Comparison

Isolated [patch](aggregate.patch) SHA-256 f8303de2a9f8beb35a5ac8a91b6330fe586e137dbf6d8b89c3202dd645c72a82 on [stock](baseline.md). See [per-cell samples](aggregate.json) and [callers](aggregate-account.json). Run [compare.py](lab/compare.py) with argument aggregate to reproduce the relative differences. Positive percentages indicate increases. The [predeclared rule](protocol.md) applies independently to every pass. Each arm verified 120 starts including warmup.

| Placement and pass | Calls | Trips | Handle median | Handle p95 | Output p95 | CPU | Allocated |
|---|---:|---:|---:|---:|---:|---:|---:|
| linux large1 | -15.14% | -11.43% | -3.90% | -6.54% | -6.17% | -10.46% | -2.58% |
| linux large2 | -15.14% | -11.57% | -7.18% | -55.38% | -54.58% | -10.32% | -8.12% |
| linux small1 | -15.14% | -11.37% | -12.26% | -0.61% | -0.96% | -10.22% | -5.06% |
| linux small2 | -15.14% | -11.44% | -4.64% | -3.73% | -3.58% | -11.02% | -4.94% |
| win large1 | -15.14% | -11.43% | -0.08% | -35.20% | -34.45% | +2.08% | -2.79% |
| win large2 | -15.14% | -11.40% | -4.24% | -23.26% | -22.66% | -27.27% | -2.47% |
| win small1 | -15.14% | -11.43% | -5.41% | -7.20% | -7.18% | +7.48% | -4.52% |
| win small2 | -15.14% | -11.43% | -7.57% | -40.08% | -39.38% | -54.17% | -3.19% |

## Reversed order

Fresh [batch](repeatAggregate.json) before fresh [stock](repeatStock.json), same frozen cells. Reproduce with compare.py repeatAggregate repeatStock. Linux small pass one also breached both p95 ceilings on the repeat. These measurements cannot override the native failure.

| Placement and pass | Calls | Trips | Handle median | Handle p95 | Output p95 | CPU | Allocated |
|---|---:|---:|---:|---:|---:|---:|---:|
| linux large1 | -15.14% | -11.43% | +0.77% | -14.73% | -14.16% | -6.55% | -1.47% |
| linux large2 | -15.14% | -11.46% | -2.16% | -8.09% | -7.87% | -5.46% | -3.00% |
| linux small1 | -15.14% | -11.43% | -7.27% | +39.70% | +38.48% | -2.95% | -3.75% |
| linux small2 | -15.14% | -11.44% | -7.79% | +8.36% | +8.37% | -10.71% | -4.95% |
| win large1 | -15.14% | -11.43% | -4.69% | +21.03% | +20.54% | -21.28% | -1.53% |
| win large2 | -15.14% | -11.43% | -3.55% | -0.33% | -0.67% | +25.00% | -5.08% |
| win small1 | -15.14% | -11.37% | -4.40% | +10.30% | +10.49% | +6.19% | -4.10% |
| win small2 | -15.14% | -11.40% | -4.48% | +2.11% | +2.08% | -43.48% | -4.00% |
