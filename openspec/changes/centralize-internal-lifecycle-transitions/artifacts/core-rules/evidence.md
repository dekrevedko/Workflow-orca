# Core lifecycle rules: implementation evidence (tasks 2.1-2.3)

This record covers the selected evaluator and the shared Core table on top of master `341adb1b`. It changes no engine project. Ephemeral routing (2.4) and Durable alignment (2.5) are not part of it, and AC-711 keeps its waiver until task 5.1.

## What changed

- `TransitionTable.cs` is the only matching algorithm. `OrcaCore.Core` owns the file and `OrcaCore.Provider.Abstractions` links it under its own namespace. All of its types are internal. No package, friend or public type was added.
- `LifecycleMachine` declares its 16 edges once. `Transitions` is derived from those rules, and `Fire` keeps its signature, error type and message.
- Provider.Abstractions compiles the evaluator but declares no lease or outbox table yet. Sections 3 and 4 add them.

The evaluator reports an undeclared state or trigger as `UnknownInput` and a valid pair without a match as `NoRule`. It runs every guard of a pair, so two matches are always a `Conflict`, even with the same target. Guard exceptions propagate. Construction refuses duplicate, mixed or incomplete rules, undeclared targets, and enums outside 0 to 63 or not backed by `int`.

## Tests

| Check | Result |
|---|---|
| Shared vectors, Core build | 30 passed |
| The same vectors, Provider.Abstractions build | 30 passed |
| Status matrix and control election, Core | 10 passed |
| Complete Core suite | 498 passed |
| [Deliberate faults](evidence/faults.txt), injected by [this script](faults.py.txt) | 27 of 27 caught by named tests, control passed |

The matrix is written by hand and covers all 90 status and trigger pairs. Its checks of the original table also passed on the unmodified source before the change, but that output was not kept. The Core inventory keeps all 458 earlier names, verified by their existing digest, and adds 40.

Two points of tasks 2.2 and 2.3 are covered as follows:

- `UnknownInput` and `NoRule` are distinct dispositions. The declared `Reason` is absent for both, because no rule matched.
- Equal deadlines are represented by several controls being due at once. The engines compare the clock with the deadline, so 2.4 and 2.5 must test that comparison.

### Regression suites

These ran on tree `4fdbcbde`, which has the same source and tests as this record's final tree. Later edits changed only this file.

| Suite | Passed | Failed |
|---|---:|---:|
| Ephemeral, Durable, Acceptance | 757, 442, 44 | 0 |
| ProviderCertification | 776 | 0 |
| Guards, ordinary Hosting | 330, 202 | 0 |
| Integration | 431 | 0 |
| PostgreSQL | 786 of 789 | 3 |
| SQL Server | 819 of 824 | 5 |

None of the eight failures comes from this change. Neither provider refers to the evaluator or to `LifecycleMachine`.

- Seven failed in a local Linux container that reaches its databases through the Docker host. All seven passed when repeated natively on Windows from the same tree.
- `SqlServerWorkerSelectionTests.ConcurrentBatchesKeepEachIssuedTurnAndPreserveSiblingOrder` exceeds its database command timeout on this machine. It also fails on unmodified `341adb1b`. In alternating runs master failed 9 of 12 and this tree 11 of 12. In the last seven pairs, under heavier load, both failed every time after 6.8 to 7.8 seconds.

The Ephemeral qualification script was not run on Windows, because PowerShell 7 is not installed there. On Linux its inventory and Ephemeral stages passed, and its Core stage stopped on 44 existing test names that contain culture-formatted dates. The 498 names run on Windows match its required list exactly.

## Measurements

The [protocol](../comparison/protocol.md) and its limits are unchanged. The harness is the earlier one with the shipped `TransitionTable.cs` and these [rules](Integrated.cs.txt). Its timed call reads the raw evaluator result, as shown in the modified [Bench.cs](Bench.cs.txt). [run.py](run.py.txt) gives the median of five alternating samples per cell. Columns give inputs / workers. Values below the 0.70 limit are bold.

| Throughput relative to the control | 1 / 1 | 10,000 / 1 | 10,000 / 8 | Relative to prototype C, same cells |
|---|---:|---:|---:|---:|
| [First integrated version, run 1](evidence/initial1.csv) | 1.03 | **0.61** | 0.70 | 0.95, 0.55, 0.64 |
| [First integrated version, run 2](evidence/initial2.csv) | 0.81 | **0.66** | **0.69** | 0.60, 0.59, 0.65 |
| [Simplified path, run 1](evidence/reviewed1.csv) | 0.97 | 1.18 | 1.08 | 0.69, 0.78, 0.93 |
| [Simplified path, run 2](evidence/reviewed2.csv) | 0.96 | 1.09 | 1.01 | 0.98, 0.89, 0.87 |
| [Shipped version, run 1](evidence/final1.csv) | 0.97 | 0.74 | 1.04 | 0.85, 0.68, 0.95 |
| [Shipped version, run 2](evidence/final2.csv) | **0.69** | 0.86 | 1.03 | 0.85, 0.79, 0.93 |
| [Shipped version, 41 passes](evidence/large.csv) | 1.04 | 0.96 | 1.05 | 0.94, 0.86, 0.93 |

**The first integrated version missed the limit.** The decision held nullable values and every call went through the general matching loop. The decision now stores plain values, and a pair with one rule returns directly. That first source was not kept. One pair of runs on an intermediate version, before table construction was simplified, was overwritten. All of its cells passed, at 0.97 to 1.24.

**One cell of the shipped version also missed it, at 0.69.** The only later change was a validation step in construction, outside the timed path. Each sample lasts about one millisecond, and the two single-worker cells vary widely. The protocol requires a repeat for noisy results, so [large.py](large.py.txt) took 41 paired passes, a size fixed in advance. The medians were 1.04, 0.96 and 1.05. The lowest 95% bound was 0.76. In the first cell the control's own 95% interval is 0.73 to 1.36, so that cell supports only a coarse conclusion ([summary](evidence/large-summary.txt)). Comparing each pass with its own control gives medians of 1.02, 1.05 and 1.06, with a lowest 95% bound of 0.98.

The protocol asks for the repeat after load subsides. This run followed the failing one within minutes, and lower load was not shown. The alternating order exposes every arm to the same load.

The evaluator is slower than prototype C in every cell, because it checks undeclared values, runs every guard and returns more outcomes. The control and the shipped version both measured zero allocation per decision and a p95 of 100 ns, which is one tick of the timer. Extra retained memory was 10 to 14 KB per cell.

### Startup cost

Constructing the four harness tables and making the first decision took a median of 78 ms, against 56 ms for prototype C and 17 ms for the control.

`LifecycleMachine.Fire`, compared between the two real assemblies with [this program](Fire.cs.txt) ([samples](evidence/first-use.csv)):

| | Before | After |
|---|---:|---:|
| Per call, without tiered compilation | 7.9 ns | 4.6 ns |
| First use in a process, default runtime settings | 22 ms | 52 ms |
| Allocation at first use | 16 KB | 30 KB |

An earlier run measured 19 ms before and 38 ms after. First use therefore costs about 20 to 30 ms more, once per process. The protocol asks for this cost and sets no limit for it.

Other programs were using part of the 32-thread test machine, so absolute rates are only indicative.

## Windows x64 publishes

Self-contained JIT, full trimming and Native AOT each published without warnings and ran the complete correctness check: 90 workflow, 32 election, 24 publication, 36 lease and 640 claim cases ([record](evidence/publish.txt)). These publish the evaluator harness, not the OrcaCore packages. They are local checks and not NF-033 release qualification.
