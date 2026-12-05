# Healthy DAG child handoff across process death

`DagFacade_HealthyChildHandoffSurvivesProcessDeath` exercises DG-P09 on
PostgreSQL and SQL Server. A parent test kills a live process at each cut
and opens the same run in a fresh process on the same database.

| Cut | State recorded before restart |
| --- | --- |
| Before admission and start intent | Created run, absent proposed start notice and empty child history |
| After admission and start intent | Committed input `21`, pending start notice and empty child history |
| Before parent join | Completed child, claimed join notice and no parent join |
| After parent join | Atomic child join and parent terminal records with the original join still claimed |
| After join acknowledgement | The same joined parent with its join notice durably dispatched |

The replacement reproduces the deterministic child identity from the run ID
and authored ordinal. It observes one admission, one child start with the
run ID as both root and parent, one child completion and one parent join.
The result is `42`. Recovery reuses the committed start notice after the
post-intent cut. A join with a lost acknowledgement is reclaimed at the
next attempt under the same notice ID. Once acknowledged, the join is absent
from a claim beyond the old lease window. An already committed join keeps the
same journal versions across replay.

The [compiled acceptance catalog](../../reshape-developer-facing-interfaces/artifacts/task-8-10-compiled-acceptance-map.md)
binds the earlier child-start-before-acknowledgement and terminal-output
handoff cases. Those cuts exercise the child stream separately from the
parent join and its acknowledgement.
