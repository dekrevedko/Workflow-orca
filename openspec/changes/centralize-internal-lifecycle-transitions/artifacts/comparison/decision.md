# Lifecycle evaluator comparison

## Recommendation for independent review

Select **C, a small immutable indexed table** for bounded, repeated transition decisions. Use it first for Core workflow eligibility. Keep current election priority, aggregate status derivation, replay and authorization in their existing owners. Require evidence of simplification for each subsequent use. Withhold the disputed outbox transitions below. No production dependency or runtime change is part of this comparison.

The [protocol](protocol.md) defined local limits before candidate timing. This is a decision-layer experiment on Windows x64 with .NET 10.0.14 and SDK 10.0.403. The representative loops use 10,000 lightweight input slots across workers, not 10,000 active workflow hosts or database sessions. Actual store tests are reported separately. The result does not predict an end-to-end workflow speedup.

| Candidate | Evidence | Decision |
|---|---|---|
| A. [Stateless directly](A.cs.txt) | All 90 raw Core pairs agreed. A configured ignored duplicate Start returned true from CanFire with no advance. A failed entry action left external state changed. The public query supplies no typed next action and reason. | Reject as a direct replacement. Further measurements require custom translation and belong to B. |
| B. [Stateless with translation](B.cs.txt) | Isolated synchronous machine per worker. A guarded rule selects a temporary slot carrying the result. No shared mutable state or business effects. The same test vectors and all three Windows publishes passed. | Reject this adapter. Allocation, latency and throughput missed the limits. Database integration withheld. |
| C. [Indexed immutable table](C.cs.txt) | One internal source, matching typed results, all three Windows publishes, no observed hot-path allocation. The [first dictionary implementation](dictionary.cs.ref) missed throughput. | Recommend the indexed variant within the measured scope. Retain the existing implementation for unsupported or disputed edges. |

The direct arm is a minimal rejection case, not a claim that Stateless cannot model these lifecycles. The adapter is one implementation with a specific configuration. It may be possible to improve it. The comparison does not establish a general performance property of Stateless.

## Environment and version limits

The host ran Windows 11 Pro 10.0.26300 on an AMD Ryzen 9 9950X with 16 cores and 32 logical processors. The isolated build resolved Npgsql 10.0.3, Microsoft.Data.SqlClient 6.1.3, Testcontainers.PostgreSql 4.12.0 and Testcontainers.MsSql 4.13.0. The fixtures requested `postgres:17-alpine` and `mcr.microsoft.com/mssql/server:2022-latest`. The runs did not record the image digests or server patch versions. Tags can move. Record container IDs, image digests and server versions at startup for the implementation comparison. The current local image cache cannot establish historical identity.

## Raw measurements

Each range shows the two independent medians of five samples. The [reducer](summarize.py) reports each cell from [run 1](evidence/array1.csv) and [run 2](evidence/array2.csv). The throughput unit is millions of local decisions per second. Each worker evaluates 120,000 timed decisions after warmup and another 120,000 for latency. The eight-worker timing uses elapsed wall time across all workers. Absolute sub-microsecond timings are sensitive to the JIT, input mix and machine. The 100 ns clock tick limits interpretation of the p95 values.

| Inputs / workers | Control | B | C | B p95 | Control and C p95 |
|---|---:|---:|---:|---:|---:|
| 1 / 1 | 147–162 | 1.62–1.75 | 209–224 | 1,100–1,200 ns | 100 ns |
| 10,000 / 1 | 207–213 | 1.53–1.54 | 229–235 | 1,200–1,300 ns | 100 ns |
| 10,000 / 8 | 791–792 | 6.78–6.89 | 874–886 | 2,000–2,100 ns | 100 ns |

B allocated 1,099 bytes per decision. C and the control measured zero in the timed loop. In the eight-worker cell median retained memory was about 410–416 KB for B, 216 KB for C and 210 KB for the control. First construction with all timed paths included cost roughly 12–15 ms for the control, 83–105 ms for B and 42–47 ms for C, including first-use runtime costs. C has a real startup cost. All arms ran identical checksums. The [initial timings](evidence/paired.csv) used a different input loop and are retained as diagnostics under the [revision note](revision.md).

The [portability output](evidence/portability.csv) records nine successful local publishes and executions. Native AOT output excluding PDBs was 1,180,160 bytes for the control, 3,055,104 for B and 1,345,536 for C. The same consumer also ran self-contained JIT and fully trimmed. This screen covers the prototype, not NF-033, other operating systems or a product release.

## Correctness and scope

[Independent checks](Check.cs.txt) covered 90 workflow combinations, 32 CR-030 priority vectors, 24 confirmation publication pairs, 36 phase/evidence examples and 640 outbox combinations. The 822 checks per surviving arm include shared election controls. Only the 90 workflow pairs were run on A. Unknown workflow inputs and competing guards in both declaration orders were additional controls. A selected result distinguishes an idempotent success from an allowed transition. Reconciliation uses prepared facts, not an invented provider authority. The pure outbox cases model normal settlement. [Five injected faults](negative.py) per surviving candidate changed start eligibility, final election, publication destination, proof acceptance and stale attempt handling. The [checks caught all ten](evidence/negative.txt) at the expected comparison. The [reference extraction](extract.py) reuses the existing Core table, election and publication switch. [Shared declarations](Domain.cs.txt) include small control projections for lease and outbox examples.

[Isolated wiring](wire.py) substituted C for Core lookup, confirmation publication, already validated quarantine closure, and typed-event mark eligibility after the existing claim checks in InMemory and SQL Server. PostgreSQL retained its SQL predicates. The actual claim, evidence, commit and recovery code remained authoritative. No live preflight read, additional dispatch or new commit was added. This is a source-level observation about the patch. The experiment did not measure SQL round trips or compare every stored byte between nondeterministic hosts.

[Matched tests](evidence/tests.tsv) list all 213 passing tests in each build. The same 67 Core, 66 Ephemeral, 60 Durable, 6 shared provider, 3 PostgreSQL, 3 SQL Server and 8 explicit process cases passed. These counts exclude the additional outbox probe runs. Process controllers force interruption before acceptance, after acceptance and after publication, reopen the store, and check the winning receipt and successor. The contender cases cover stale and fresh owners. Test assertions check operation-specific effects and committed evidence. This is targeted regression evidence. Broader integration and full implementation coverage remain open.

## A separate outbox finding

[Probe](outbox.patch) · [InMemory](evidence/InMemory.tsv) · [PostgreSQL](evidence/PostgreSqlDurableProviderOptions.tsv) · [SQL Server](evidence/SqlServerDurableProviderOptions.tsv)

Each fixture claims a fresh row, enters typed external dispatch where applicable, calls MarkAsync with a specific target and reads the store again. This is a characterization of existing behavior. The same values were observed with C wired.

| Kind | Request Claimed, Pending or undefined enum value 999 |
|---|---|
| Entered typed workflow event | All three refused each request and retained Claimed. |
| Untyped workflow event | PostgreSQL refused all three. InMemory and SQL Server accepted each requested state, including 999. |
| Other kind named probe | All three accepted each request, including 999, and the read returned the requested value. |

PostgreSQL checks the allowed destinations for the publication path before checking typed entry. InMemory and SQL Server condition this restriction on event identity. The ordinary update path also accepts undefined targets. Keep these rows out of migration. Resolve the legal settlement target set and existing-data recovery separately before tightening the provider contract. These observations cover the tested fixtures only.

## Maintenance and limits

The direct probe uses 28 nonblank, noncomment lines. B adds 31 lines of translation and C adds 48 of evaluation beyond the same declarations. B and C share domain types and policy rows. Adding a guarded reconciliation outcome uses one new row and an independent expected result in each design. Neither needs a second matching algorithm. A calls the package directly and cannot supply the selected typed reason without translation. The temporary wiring and tests are excluded from the evaluator counts. The shared domain template has 80 nonblank, noncomment lines including the control. Independent checks occupy 89. The adapter uses Stateless 5.21.0 through the private test consumer. Its net10.0 runtime closure adds Stateless.dll. C requires a linked source and namespace separation across two assemblies. B requires the package and the adapter. Neither choice needs a public machine type.

## Conditions for implementation approval

The recommendation covers the Core lookup strategy only. Both B and C collapse unknown input and a valid pair without a matching rule into the same default rejection (Reject/Illegal). The probes show refusal but cannot prove the distinct reasons required by the design. Neither prototype provides the complete immutable inspection API. Before signing off [task 2.2](../../tasks.md), require distinct invalid-input and no-match results, stable rule identities and immutable inspection that runs no guards. Derive CanTransition from the same Apply decision.

The measured C domains use small nonnegative int-backed enum values from 0 through 63. The prototype bounds the dimensions and checks declared sources and triggers. It does not validate targets or reject gaps in the enum values. Before migration validate the full domain and every configured target, reject unsupported shapes safely and test sparse, negative and out-of-range cases. Keep one permanent rule source. These checks and a production builder may change costs. Repeat the measurements on the integrated code.

The restart tests exercise lease confirmation. Prepared expiry flags and InMemory examples cannot establish post-lock expiry behavior or recovery from a lost outbox settlement reply on either SQL provider. Withhold both equivalence claims and outbox migration until [task 4.2](../../tasks.md) reproduces both schedules on PostgreSQL and SQL Server with actual lock waits, lost replies, reopened stores and assertions on the persisted outcome. Resolve the separate target-state discrepancy before migrating those edges.

## Reproduction

From the repository root with the pinned commit available, use PowerShell 7, Python 3, SDK 10.0.403, a primed local NuGet cache, the Windows native toolchain and Docker Linux containers. The [runner](run.ps1) uses disposable exports and fresh output directories. For the initial diagnostic use [dictionary.cs.ref](dictionary.cs.ref) and [initial-bench.cs.ref](initial-bench.cs.ref) in place of the revised C and Bench templates.

~~~powershell
$here = 'openspec/changes/centralize-internal-lifecycle-transitions/artifacts/comparison'
python -B "$here/summarize.py"
pwsh -File "$here/run.ps1" -Mode Decisions -Output C:/codex_scratch/workflow-orca/lifecycle-transitions/repeat-decisions
pwsh -File "$here/run.ps1" -Mode Stores -Output C:/codex_scratch/workflow-orca/lifecycle-transitions/repeat-stores
~~~
