# PostgreSQL worker selection

## Scope

PostgreSQL 17 Alpine on Docker Desktop, .NET 10.0.403 Release. The worker changes were exercised in the working tree based on 4a312ed5 with two independent service providers and separate connection pools. The [mixed-version process rehearsal](pending-start-baseline.md) covers actual process replacement.

The authority row stores the latest execution identity, reader obligations and partition. Generated columns expose these in the transaction that saves the authority. Selection uses the indexed execution key and requires every live reader, even when the plan is unchanged. Unmarked control traffic retains its original routing. Missing activation repair examines up to eight rows per turn and advances a wrapping cursor. It uses only the durable checkpoint protocol or, in the absence of a checkpoint, the start fact. An unreadable checkpoint cannot silently remove a reader requirement by falling back to a start.

## Real database controls

- Run `dotnet test tests/OrcaCore.Providers.PostgreSql.Tests -c Release --filter "FullyQualifiedName~WorkerSelection|FullyQualifiedName~InitializationFaultTests"` with Docker available.
- A stale incarnation, wrong partition, absent execution or mismatched nominal reader cannot claim marked continuations. Old writers leave a publication available. Two short claims expired and a compatible second root reclaimed each at attempt two. The original attempt could no longer release its replacement.
- Cancellation, cleanup and a due workflow deadline remained discoverable with an incompatible reader. The repair case left the first attempt for a compatible worker after another worker rebuilt the missing activation.
- Both concurrent bootstrap schedules captured the same native catalog. The altered migration test rejected startup and retained the original continuation, activation and timestamp until healthy recovery. The native verifier checks generated fields against the original definition, plan and manifest digest.

## Unsupported queue prefix

The fixture populated 4,096 earlier v2 rows and two v1 rows on each lane. One worker advertised a single key per capability family. A second worker advertised those keys plus 256 irrelevant entries in each family. Both workers used a batch size of one.

| Measured provider calls | First run | Aggregate verification run |
|---|---:|---:|
| Forward inbox, handoff retry and expired authority discovery, one call each | 36.85 ms | 37.20 ms |
| Two concurrent continuation claims | 77.81 ms | 73.41 ms |
| Two concurrent publication claims | 50.34 ms | 46.42 ms |

The two concurrent claims on each lane returned different eligible records at attempt one. All 8,192 unsupported outbox records still had zero dispatch attempts and no claim deadline. The 4,096 earlier inbox records had exactly one previously seeded failure each and no poison. All v2 start intents remained pending. A v2 worker then selected the earliest unsupported work directly.

With an empty capability set the aggregate backlog then had three groups, all deferred. It counted all 4,098 starts and 4,095 remaining rows on each outbox lane. No version keys were emitted. A separate one-group page limited version-level results without limiting the aggregate counts.

These timings include provider calls and local transport under concurrent test load. The two samples exclude fixture setup and do not establish a service-level target. The skew case inserts synthetic protocol coordinates and opaque bytes directly into PostgreSQL. It tests selection and receipts independently of business decoding.
