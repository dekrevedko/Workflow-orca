# SQL Server post-stop settlement

**The earlier stock failure remains unexplained.** Both current runs passed. The diagnostic observed one more claim request after the first empty drain observation. It returned no records. An empty read alone cannot prove that all committed records are visible.

## Reproduce

Run [drain.py](lab/drain.py) at the repository root using SDK 10.0.403 and a fresh scratch directory outside the checkout. The [report](drain.json) includes both original sample sets with whitespace normalized, source and log hashes, image IDs, per-request data and the diagnostic counters. Use the same images for a comparison. The harness refuses a checkout whose grouping sources differ from the requested revision.

~~~powershell
python -B openspec/changes/optimize-sqlserver-workflow-storage/artifacts/lab/drain.py C:/codex_scratch/workflow-orca/sql-start-141/optimization-review/drain-repeat --revision e5b6bb573325512fc9ef0d066fc0a5695854b8be
~~~

Each arm exported the baseline separately, used three logical processors and started a Linux .NET 10 peer sharing the network namespace of a new SQL Server 2022 container. Both used the administrative fixture with READ_COMMITTED_SNAPSHOT off. The existing visit counter, handle timings, grouped claims, eight-worker limit, 96 one-second timer workflows, output checks and final assertions were common to both. Stock retained the original settlement meter. Diagnostic added observation to the meter and read the complete persisted continuation lane via two new nonpooled SQL connections bracketing the original post-stop verification.

| Arm | Outputs in seconds | Drain in ms | Requests | Attempts | Marks | Releases | Distinct records | Held after stop |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Stock | 17.135 | 495.746 | 162 | 484 | 481 | 3 | 480 | 0 |
| Diagnostic | 17.495 | 471.680 | 157 | 484 | 481 | 3 | 480 | 0 |

Each arm produced 96 correct outputs, with one step invocation and one terminal event per workflow. Marks count settled attempts including retryable transitions. The diagnostic saw 480 distinct dispatched IDs on read 156. The 157th read added none. Both fresh connections found the same 480 dispatched records across all 96 streams. Record ID, stream, state, attempt, generation and revision were identical. No unseen or residual rows remained.

## What the controls establish

The [meter](../../../../eng/qualification/ContinuationScheduling/Grouping/ContinuationMeter.cs#L117) tests only IDs already observed. The [locked-authority control](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerWorkerSelectionTests.cs#L26) demonstrates that a committed sibling can be hidden during an empty poll even after the first signal dispatched. The [admission path](../../../../src/OrcaCore.Engine.Durable/Driver/DurableContinuationPump.Admission.cs#L130) can release a claim if stop arrives before admission. A subsequent retryable row would fail the final dispatch assertion. The original failing log preserved the ID but lacked the final state, attempt and timeline needed to confirm that sequence.

This is one pair on a later baseline. The fresh SQL sessions cover a bounded interval after shutdown. They do not establish long-term quiescence or recovery across a server restart. Preserve the [historical failure](measurements.md), the existing dispatch assertion and the separate timeout investigation. No performance promotion follows from this pair.
