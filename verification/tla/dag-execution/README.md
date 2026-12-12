# Two-owner DAG execution

Run from the repository root with PowerShell 7. The runner initializes the pinned
TLA+ tools, checks the profiles in [profiles.json](profiles.json) and records
results, source hashes and TLC logs under `.codex-run/dag-execution`.
Use a fresh output directory for each run. The supplementary `dag-inputs.json`
captures DAG and Lean sources alongside the shared source manifest.

```powershell
./verification/tla/dag-execution/Invoke-DagExecution.ps1 -OutputDirectory .codex-run/dag-execution
```

[DagExecution.tla](DagExecution.tla) models one root and two owners. Each grant
captures an epoch and the journal position. A packet can arrive after expiry,
replacement, or restart. Each owner retains at most one packet. A new grant can
replace its old packet. The first outstanding acknowledgement can be lost and
retried while later turns commit. The journal and checkpoint change together.
A join includes terminal closure. Cancelling before start closes immediately.

The normal model permits at most one expiry and one crash with restart, three
logical commits and four grants. The finite bounds follow from the transitions.
TLC checks them without cutting off states. Both normal profiles explore 1,032
distinct states with these bounds.

| Profile | Expected result |
| --- | --- |
| Safety | With no fairness assumption, bounds hold, the checkpoint equals the journal, only the live owner writes, commits are unique, work never restarts after cancellation and the terminal journal stays fixed. |
| Progress | Eventually the run stays terminal with no packet, outstanding receipt or crashed owner. Grant, delivery, restart and receipt retry each have weak fairness. |
| NoFence | A late packet violates `FreshOnly`. |
| Reappend | Retrying a receipt violates `OneCommit`. |
| OldHead | Restarting one record behind violates `CurrentHead`. |
| NoFairness | Stuttering can violate `Progress`. |

The last four profiles must produce the named counterexamples. Weak fairness
requires a continuously enabled action to eventually occur. It says nothing
about which owner wins. Expiry is an abstract event. Real clocks, FIFO order,
arbitrary graphs, repeated failures and database isolation are outside this
model. See the [Lean proofs](../../lean/README.md) for single-run histories
and the separate provider tests for database behavior.
