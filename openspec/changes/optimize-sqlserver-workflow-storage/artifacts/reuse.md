# Append authority reuse

**Reject.** Even preserving both activation checks, the trial eliminates six commands per measured start. Median handle improvements never reached the required 10%. Both Windows large passes were slower. Keep the existing second lock and read.

## Ownership by path

- Workflow creation and subsequent fenced append both enter AppendWorkflowAsync. PrepareWait runs before the reservation. LoadAppendAsync reserves discovered dependencies and locks the instance, including initialization for a missing key. The callback retains that exact object and transaction for one admission decision. The locked read covers ID, incarnation, expected payload and the creation bit. Initialization saves the inert row before any reuse.
- DiscoverAppendAsync, the key and counter reads, stream head load and opening the engine do not write the authority. They can wait. A changed discovery restarts the transaction. On re-entry the candidate clears the captured state before loading anything. A collision in dag_runs aborts without an admission decision. Validate the transaction, connection and instance, recheck the pinned store and read fresh provider time at the existing final boundary. Allows still examines epoch, control, grant, intent, deadline and obligations. The engine still checks stream position.
- Wait, inbox, fanout, cancellation and governance effects receive no independent cache or shortcut. InsertWait and Committed stay conditional, the post-decision authority save survives ordinary rejection, and an exception still rolls back. Explicit claim settlements, cleanup, receipt publication and later appends own separate transactions. The reference cannot cross a retry or return to a pool. The separate DAG path is excluded entirely.

The trial passed 41 Release tests across start isolation, DAG creation, response faults, stale continuations, timeout reuse, routing and the fenced DAG control. This is a bounded one-path experiment. No evidence licenses reuse after a callback that can mutate authority, after an unverified dependency change or across an uncertain commit.

## Comparison

Isolated [patch](reuse.patch) SHA-256 ce38887f1c92d2fa4d82ec42b0c6edd0f5ba9bf96cc42e5cf096f4d17e32a2dd on [stock](baseline.md). See [per-cell samples](reuse.json) and [callers](reuse-account.json). Run [compare.py](lab/compare.py) with argument reuse to reproduce the relative differences. Positive percentages indicate increases. The [predeclared rule](protocol.md) applies independently to every pass. Each arm verified 120 starts including warmup.

| Placement and pass | Calls | Trips | Handle median | Handle p95 | Output p95 | CPU | Allocated |
|---|---:|---:|---:|---:|---:|---:|---:|
| linux large1 | -3.24% | -2.52% | -3.04% | +8.75% | +8.76% | +0.59% | +4.28% |
| linux large2 | -3.24% | -2.42% | -3.12% | -56.56% | -55.77% | -6.23% | -10.24% |
| linux small1 | -3.24% | -2.38% | -6.19% | -5.17% | -5.38% | +6.87% | -2.98% |
| linux small2 | -3.24% | -2.48% | -1.35% | -6.83% | -6.64% | -3.25% | -2.17% |
| win large1 | -3.24% | -2.45% | +2.77% | -35.61% | -35.01% | -45.83% | -4.25% |
| win large2 | -3.24% | -2.42% | +0.03% | -4.41% | -4.23% | -22.73% | -1.23% |
| win small1 | -3.24% | -2.45% | -3.94% | -10.12% | -9.90% | -2.80% | -2.57% |
| win small2 | -3.24% | -2.45% | -1.94% | -29.54% | -29.03% | -8.33% | -2.05% |
