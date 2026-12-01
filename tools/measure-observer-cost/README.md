# Observer cost at ed1caad9

This study measures the existing bounded workflow output wait and first-usable DAG wake on PostgreSQL 17 and experimental SQL Server 2022. The decision concerns one avoidable write inside the relational DAG store. All harness changes run in disposable checkouts.

[DAG results and decision](results/README.md) · [Durable workflow wait measurements](workflow/README.md)

## Decision criteria

Use 100 subscriptions on one run as the working population and 1,000 as a stress case. Use 250 ms for repeated append p95 and for the terminal append plus an immediate remote claim and checkpoint read at 100. These are exploratory targets for this experiment. Dispatch scheduling and network deployment latency are outside the terminal measurement.

Prototype skipping writes if time inside UPDATEs of unchanged persisted subscription rows exceeds half of repeated append time at the stress population on either provider. For a production proposal, look for at least 20% lower repeated append p95 at high population in both independent rounds on each provider, check smaller populations for regressions, and pass wake races on all three providers. Qualification of a production change is a separate decision.

## DAG measurements

Use `--revision <commit>` to run the clean benchmark or `--races` against a specific product revision. The default reproduces the original study at `ed1caad9`. [PostgreSQL production qualification](results/postgresql-promotion/qualification.md)

Run `python tools/measure-observer-cost/measure.py --output <new-directory>` with Git, Python 3, the repository .NET SDK and Docker. Pass `--dotnet <path>` to select the SDK or `--provider PostgreSql` or `--provider SqlServer` for a single database. PostgreSQL uses a fresh Testcontainer per case. SQL Server uses a shared Testcontainer with a fresh schema per case. SQL Server requires an environment that can run the repository's SQL Server Linux image.

Run separately with `--profile` for statement attribution. The timing cohort uses unmodified shipping sources. The diagnostic patch counts awaited subscription UPDATE commands and driver-reported affected rows. It checks the run, recipient, cursor and expiry against a copy of the loaded rows under the same transaction. Time in UPDATE includes the provider round trip. Owned time starts after acquisition of the PostgreSQL run advisory lock or SQL Server workflow application lock and ends when the commit returns to the client. Neither is a server-side lock-wait measurement.

For each population (0, 1, 10, 100 and 1,000), the writer acquires a fence, admits a node and releases the fence. The first admission creates notices. The following 20 admissions keep the first usable notice for each stalled recipient. The mixed case uses ten subscriptions across two recipient host IDs. One host acknowledges nine subscription notices and any unaddressed progression hints after every admission. Its subscription cursors stay fixed. The other host keeps one notice pending. Mixed-case latency includes the effects of draining those progression hints. Bulk seeding after the first real subscription is fixture setup outside the measurement. A one-node run exercises the terminal append and immediate remote claim of the older wake, followed by a read of the terminal head. At 100 the clean timing cohort repeats this terminal case ten extra times. Treat first and terminal single observations at the other sizes as samples. The fixture asserts stream versions and outbox counts while collecting timings. The reported pending count is sampled before terminal commit. The final slow-recipient claim remains claimed. The transaction clock is held fixed so all subscriptions stay live throughout. Renewals and expiry are exercised by certification tests. One writer owns the run; this measures service time and excludes concurrent writer queuing.

The provider fixtures and shared test helper are copied into the pinned checkout by the runner. JSONL contains per-operation samples and validation counters. JSONL, environment metadata and TRX stay in the result directory. Temporary builds are discarded. Use the midpoint median and nearest-rank p95 within a cohort and keep independently started cohorts visible. For 20 repeat appends that p95 is the 19th value in order. For 11 target terminal pairs it is the maximum.

## Scratch prototype

Pass `--variant skip` to apply [skip.patch](skip.patch) to the disposable checkout. The patch snapshots immutable observer rows before running a command, which can mutate the loaded dictionary in place. For each resulting row it checks subscription ID, run, recipient, persisted cursor and absolute expiry. A match skips the SQL UPDATE. Inserts, changed rows, identity-conflict checks and pruning use their original paths. The transaction still reads and scans the observer set.

Run `--variant skip --races` for in-memory, PostgreSQL and SQL Server wake certification. The two relational fixtures also run a fresh-connection control for identical renewal, changed expiry with an unchanged cursor, recipient mismatch and unsubscribe. Run with `--variant skip --profile` to count affected rows independently of the timing comparison. Use `--variant skip` alone for clean prototype timing.
