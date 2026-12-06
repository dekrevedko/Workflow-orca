# G06 amendment — authoritative public StartedAt

The real PostgreSQL installed journey's three processes finish, but its independent
semantic oracle rejects child timestamps: the success child's public StartedAt
changes from 05:01:08.928893 to 05:01:13.804396 UTC after resume; cancellation
changes 05:01:12.910703 to 05:01:19.543901. Parent DAG times stay stable. The run
is retained under `.codex-run/dag-coverage/G06/development-5/PostgreSQL` and earns
no qualification. Do not weaken the oracle to accept this behavior.

The facade maps projection CreatedAt. Checkpoint mapping omits aggregate dates;
suffix replay can recreate CreatedAt from an arbitrary later event and overwrite
the projection. The immutable public origin is the first committed same-instance
WorkflowStartedEvent.OccurredAt, distinct from DAG node logical admission time.

Astra 6.2 formally approved this bounded repair design on 2026-12-05. Resolve
origin lazily on the first successful public GetSnapshot request per instance
binding/handle, after the existing projection lookup. Require first WorkflowStarted,
matching instance/definition ID/version, and no duplicate start in the stream.
Do not add a new requirement for optional legacy fingerprint metadata. Reject
missing/malformed origin behind a present projection visibly; preserve existing
InstanceNotFound when projection is absent. Propagate provider I/O/cancellation.

Cache only a validated timestamp on that handle, never full history, a failed
Task or a caller's token. No provider I/O under locks; concurrent first reads may
duplicate benignly. Do not introduce history reads/fallibility on StartOrGet,
GetInstance, GetState, cancel/terminate or driver turns. Current provider API has
only LoadTail(after): disclose one full history read on first snapshot per handle.
No cross-host map, public API, persistence schema or metadata migration is needed.
Raw projection/aggregate CreatedAt correctness is a separate limitation; terminal
CompletedAt continues to come from its terminal projection.

Tests first: compare fresh/replayed/reopened/terminal public snapshots against an
independently observed committed stream-first start, including an already-stale
projection. Distinguish admission/start origins. A cancelled or failed first read
can retry; successful repeat skips history loading, but projection existence is
checked every snapshot. Missing/wrong/duplicate starts fail; legacy absent start
fingerprint remains readable. Preserve completion time. Source control restores
projection-derived StartedAt and must fail the new regression. Finally execute
the actual installed public PostgreSQL and experimental SQL Server journeys.
Implementation and actual evidence still require Astra reviews.
