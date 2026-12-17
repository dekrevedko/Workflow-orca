# RC2 recovery rebuild

**Unpublished. Qualification in progress.** The [previous archive](../hosted/README.md)
missed the twelve-hour sustained load and restore limits. Its evidence is retained separately.

Use the [hosted build](https://github.com/dekrevedko/Workflow-orca/actions/runs/49989369241)
from `46779062ec080c056c0a53b54fcea7c3c2d29e5f`. Match [build.json](build.json)
and [SHA256SUMS](SHA256SUMS) before using any of the twelve packages.
The [test reports](trx.json) record 3,176 passes, eight unexecuted tests and
zero failures. The [six native profiles](native.json) cover 392 cases across
Windows and Ubuntu. [Engine verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/49989372777)
and [Lean DAG validation](https://github.com/dekrevedko/Workflow-orca/actions/runs/49989376298)
passed on the same source.

The PostgreSQL pilot uses four parallel restore jobs for this archive alone.
Restore into a fresh, isolated target. Keep consumers fenced until validation
succeeds and discard the target after any failure. Parallel restore commits
objects independently. The [PostgreSQL restore manual](https://www.postgresql.org/docs/17/app-pgrestore.html)
explains the transaction restriction. The 60-second restore-through-drain
limit and per-window load thresholds are unchanged.
