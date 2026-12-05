# Cancelled DAG mapper returns after run termination

Base `800fe606`. The existing three-provider scheduler case now verifies the
return from a mapper that stayed physically blocked through cancellation. A
healthy run succeeds on the same coordinator while the mapper is blocked.

The test waits for the terminal run's checkpoint visit and a later marker run
before releasing the mapper. It then holds another terminal checkpoint read
while the mapper thread exits and waits for a second marker to complete. The
durable tail and stream version are identical before and after the late result.
The run has no mapped input or child instance, and the blocked mapper was
invoked once. The scheduling barriers use the existing provider probe, while
checkpoint and tail reads reach the real store.

The Release build passed with warnings as errors. The existing
`DagScheduler_ProgressesTwoRunsAndCancelsBlockedMapper` wrapper passed once each
on in-memory, PostgreSQL and experimental SQL Server. This adds the
late-result refusal and worker-exit evidence for DG-P19. The separate
controlled provider-clock and retained successful-result case remains open.
