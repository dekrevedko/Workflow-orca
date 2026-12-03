# Bounded DAG observer admission qualification

The implementation is `b0bc34480dc7ae2e200de9b696661f20f9d09005` with reviewed tree
`8c5843d3b2f4938bb2bcc21c603511301ad19fd8`. The candidate integration at `42c0e9db`
adds the companion and native qualification evidence. The 11 production files at that
checkpoint match the independent benchmark input. The binary diff from `ba1d27d3` over `src/` has SHA-256
`0afed3a00f111c88853c89703225eb37a24139a2f94e9ccce763ac7f332bcb5a`.
Follow-up `9b1977bc` fences the Hosting recheck by the observed stream version. The
timed commands enter through provider ports and exercise the `b0bc3448` provider code.

## Implementation

One host boot shares the provider lease for callers at the same run ID and stream version.
The final caller holds the observation through exact unsubscribe. Admission and renewal
check the 64-live-registration limit inside the existing provider transaction. A pending
public wait at capacity receives the typed exception after its authoritative recheck.
The child-only recheck shares a timer and backoff per host and run. Relational mutations
load only live observers and a requested identity when needed. Bounded cleanup advances
past live claims and poison while preserving the addresses and evidence they hold.

The first source review found a retry after denial on a newer pending head, a maintenance
cursor that reset between calls, a second connection held during unsubscribe, and backoff
owned by each caller. The revised source and its canonical
and numbered declarations received independent review. The compiled allowlist recognizes
the capacity error construction and translation on the existing friend edges, and the
exhaustive public snapshots reflect the typed error and provider admission outcome.

## Measured envelope

Two independent runs on Windows 11 with a Ryzen 9 9950X, Docker, .NET SDK 10.0.403,
PostgreSQL 17.10 Alpine and SQL Server 2022 Developer executed 26 named cases per
provider in each run.
The backend order was reversed in B. One writer committed one run at a time. The
recipient used a separate store. At 64, one registration came through the provider API
and 63 were seeded with the same head and lease expiry under a shared peer identity.
This gave two recipient identities. The semantic tests also exercised admission and
renewal through the provider API.

| Provider | Live registrations | Repeated append p95 A / B | First append p95 A / B | Terminal append and remote claim/read p95 A / B |
| --- | ---: | ---: | ---: | ---: |
| PostgreSQL | 0 | 56.27 / 52.41 ms | 50.80 / 50.54 ms | 7.35 / 8.04 ms |
| PostgreSQL | 64 | 53.22 / 56.33 ms | 82.11 / 82.14 ms | 20.98 / 26.70 ms |
| SQL Server | 0 | 111.86 / 116.06 ms | 2,226.45 / 124.51 ms | 27.34 / 32.50 ms |
| SQL Server | 64 | 147.03 / 141.70 ms | 176.56 / 188.36 ms | 111.35 / 3,912.57 ms |

Per provider and cohort, each population has 20 repeat samples, 12 first appends,
and 11 terminal cases. The first-append sample combines 11 fresh one-node runs with
the first append from the 21-node repeat workload. The zero-registration terminal cells cover the append alone.
The subsequent checkpoint read was untimed.
The terminal measurement at 64 starts the remote claim and checkpoint read immediately
after the terminal append. Nearest-rank p95 at 11 pairs is the observed maximum.
SQL Server's 64-registration medians were 71.99 and 72.33 ms. The 3,912.57 ms pair
included a 3,867.10 ms append. The next-largest pair in that cohort was 86.67 ms.
Zero registrations also exhibited a high first-append tail.

The PostgreSQL p95 measurements at 64 support the exploratory 250 ms budget for this
local workload. Deployment-wide latency remains unqualified.
SQL Server remains experimental. The earlier uncapped 1/10/100/1,000 evidence tracked
a different source revision. At 1,000 stalled registrations, PostgreSQL's promoted
write-skip repeated p95 was 98.4 and 103.3 ms, and its first append was 586–588 ms.
Experimental SQL Server's repeated p95 was 719.3 and 739.5 ms. These comparisons
describe different observer populations and runs. [Historical measurements](../../../../tools/measure-observer-cost/results/postgresql-promotion/qualification.md)

At 64 live registrations, the first append grew addressed pending slots by 64.
Subsequent appends and the terminal commit created no additional pending slots for
the stalled recipients. Four cases per provider across the two cohorts started with
256 expired rows and a replacement store boot. Appends preserved 64 live and 256
expired. A maintenance request capped at 17 removed exactly 17 and left all 64 live.

## Transaction measurements and recipient restart

A separate instrumented run passed 26 cases per provider. The wall-time values below
are client measurements through commit acknowledgement. Transaction time starts before
beginning the transaction. Ownership time starts after the run advisory lock on
PostgreSQL or the workflow application lock on SQL Server. These measurements include
subsequent database round trips.

| Provider | Operation at 64 live registrations | Transaction p95 | Ownership p95 |
| --- | --- | ---: | ---: |
| PostgreSQL | First append | 82.54 ms | 82.13 ms |
| PostgreSQL | Repeated append | 53.74 ms | 53.32 ms |
| PostgreSQL | Terminal append | 12.86 ms | 11.75 ms |
| PostgreSQL | Repeated append with 256 expired | 54.28 ms | 53.91 ms |
| SQL Server | First append | 420.39 ms | 419.00 ms |
| SQL Server | Repeated append | 143.76 ms | 142.33 ms |
| SQL Server | Terminal append | 61.90 ms | 60.52 ms |
| SQL Server | Repeated append with 256 expired | 139.45 ms | 138.03 ms |

The appended state materialized exactly the live registrations even with expired rows
present. Lease acquisition and release materialized none. All nonempty cases inserted
64 logical addressed slots on the first append and zero afterward. These counts track
logical writes. Server wait time and physical log writes are outside the measurement.

Four untimed real-provider tests covered renewal and restart under a paused recipient,
plus two independent store instances contending for the final slot. Renewal kept the old
registration live past its original expiry. Its first usable notice arrived after the
original expiry and remained pending across recipient replacement. A replacement saw
`AlreadyChanged`, read the head, registered there, and claimed only its own next notice.
Cleanup removed the expired old registration and kept the live replacement.

The 160 raw outcomes, fixture, instrumented overlay and reproduction steps are held
with the local qualification logs.

## Repository and package checks

The release build used `dotnet build OrcaCore.slnx -c Release -warnaserror` and completed
with zero warnings and errors. The independently reviewed test-only follow-up `deb6f4a7`
uses a committed terminal record and an armed fake timer to synchronize the denial schedules.
The same-version fault case reproduced an invalid change result before the `9b1977bc` fix.
The corrected Hosting gate requires a newer journal head for a terminal or fault result.
All six capacity-denial cases passed independently after that change, including a newly
committed public fault and an internal waiter at an already faulted head.

| Default local lane | Passing cases |
| --- | ---: |
| Core | 408 |
| Ephemeral | 691 |
| Durable | 264 |
| Hosting | 155 |
| Acceptance | 37 |
| In-memory provider certification | 298 |
| Integration | 11 |
| Infrastructure | 324 |
| PostgreSQL | 302 |
| SQL Server | 268 |

The complete database lanes ran with `42c0e9db`. Core, Hosting, Infrastructure and the
packed consumer ran again with the `9b1977bc` source. The repository-rooted `Dag` filter
also passed all 36 PostgreSQL and 35 SQL Server cases at that source. These runs cover
the opposing append/cursor and append/claim orderings, recipient process restart,
independent last-slot admission, and cleanup through a one-connection pool.
The initial isolated-output SQL restart probe required a repository-rooted rerun for
its process fixture to locate the solution.

The Hosting cases include 2,048 callers sharing one registration, cancellation isolation,
cleanup fencing, terminal and newer-pending reads after denial, and capacity during renewal.
The child test exercises the shared recheck coordinator directly. The same-host regression
and all eight focused cases passed in a separate independent run. The final barrier changes
were independently exercised in three Release cases.

`eng/Pack-Packages.ps1` packed the twelve `0.0.0-phase0` packages from candidate source
`9b1977bc`. `eng/Test-Packages.ps1` restored the OrcaCore packages from that feed into a fresh cache
and executed the ephemeral value, DAG output/cancellation and protected companion journeys.
The `ProviderCommitBenchmarks.AppendCommitBatch` dry run completed one benchmark.
