# P07 installed admitted-work recovery

The prospective Astra 6.3 review is saved at
`C:/codex_scratch/Workflow-orca/provider-fault-2026-12-11/astra63-p06-p07/P07-concrete-design-review.json`
(SHA256 `689352bf1c3e2e94d6713779656089e45d94c45372d7ef70144196002b6d85f8`).
This case adds a current-package ordinary-workflow recovery row to the earlier
PostgreSQL V1 two-host DAG/load pilot. It does not repeat that pilot's workloads,
timings or repetitions, and does not qualify production, PITR or mixed versions.

Use two owned independent PostgreSQL 17 clusters with distinct system identifiers,
data directories, restricted workflow credentials and secrets. Preserve the same
identified current packages, definitions, host options and seven-library closure
across external role processes. Reuse P06's archive/PE/PID/nonce/consumer proof and
complete native frames, keeping P06 helper defaults unchanged.

At source, A holds a capacity-one scoped lease at its original typed event wait;
B is queued behind A and has not entered the protected body. Both get an absolute
30-minute workflow deadline from actual start. A's ticket review deadline is a
separate property; the pool's one-hour review interval is not a lease TTL. C uses
ordinary Publish to commit a logical effect in an independent sink database before
receiving a deliberately retryable acknowledgement. Keep logical dedup rows and
append-only delivery attempts separate. Neither consumer receives admin rights,
and the sink credential cannot access either workflow database.

Stop and join source workers, fence all workflow writer roles, terminate sessions,
prove zero sessions and capture all tables/sequences. Take a consistent custom
pg_dump, copy the real archive outside its container and measure it. Recompare the
fenced frame. Then briefly admit a single ingress-only source process to accept
an exact persisted A event without driving it: require Applied, the original wait
match and a fresh Pending Continue, with no resume, release or external effect.
Join it, refence the source and prove no further workflow-store mutation.

Restore the exact archive into the empty independent target with workflow login
still fenced. Compare every native row and sequence before provider initialization,
catalog access or a target worker. Save an operator reconciliation manifest bound
to the archive, both stores, packages, definitions, source cut and suffix, every
lost admission and external effect, retaining C's logical effect and replaying only
the identified A input. Unknown input/effect or an unverified fence must reject
admission without starting any target worker or ingress and leave state unchanged.
This is the rehearsal controller's admission interlock, not a new product feature.

After reconciliation, admit target worker 1 before ingress. Require C's actual
redelivery and content-checked dedup to acknowledge durably. Before any
A replay, preserve A's original ticket, ownership, wait, checkpoint deadline/timer,
B's queue/registration and the immutable G history prefix. Replay the exact A event as Accepted then
Duplicate, consume its original wait once and release its original ticket through
normal lexical completion. B must receive a fresh grant before its first physical
entry. Require A/C terminal, B's exact business wait, no in-flight B attempt or
pending resume, and every outbox row Dispatched/unleased. Fail immediately on
duplicate physical calls, unexpected terminal state or worker exit. Capture two
stable complete frames and the sink, stop and join worker 1, then enforce target
NOLOGIN, zero sessions and a real denied reconnect. Compare all 30 relations
before stop, after stop/fence and after the next worker's readiness. Rotate the
credential, then start worker 2 with a distinct gate directory. Only then send B's
exact Accepted/Duplicate. The controller records the actual monotone stop/join,
fence, equality, rotation and new-process order; no worker 2 launches on failure.

At every protected Enter/Resume, append the physical invocation before asynchronous
checks. Bind PID/nonce, instance, step operation/attempt and protection token to
public diagnostics plus independent native W/G at a bounded application step
barrier. The native owner, registration, requirement, grant time and ticket must
corroborate the snapshot. A retains its source Enter and gets one target Resume;
B gets worker 1 Enter and worker 2 Resume on one new ticket. Worker 2 reads all
three warm outputs. Check final typed outputs cold,
unchanged original history, deadlines, empty active obligations, released capacity
and unchanged fenced source. Never fabricate management release or stop evidence.
The two original future workflow-deadline scheduler rows may remain as passive
handoffs after early completion. Require exact preserved identities/deadlines,
unclaimed rows, no active runtime timers and no timer-fired/timeout fact. This
rehearsal does not execute their eventual due-time or retention cleanup.

The amendment follows the reviewed drain/cold policy. Hosted `d02a38f0` with two
simultaneous target workers failed: B entered twice with one operation/token and
attempt, then the fixture's Held diagnostic assertion failed and B quarantined.
Physical overlap and the cause of the intervening position change were not proven.
DR-014 permits at-least-once business effects. The failed trace remains in
`P07-live-worker-boundary.json`; this sequential schedule does not repair or qualify
simultaneous-worker ambiguity, and does not assert global exactly-once execution.

Meaningful controls must reject missing fences, foreign stores/archives, altered
pre-provider frames, unknown reconciliation entries, route/payload mismatch,
deadline/ticket drift, duplicate physical entries and duplicate logical effects,
plus wrong handover actor, missing fence, pending work and changed fenced state.
Captured-artifact controls are labeled as verifier checks, fail their named
property, and restore passing flanks. Exercise a conflicting effect payload against
the actual sink when practical. Timeouts and infrastructure errors are not kills.
Release and join all processes/barriers and remove only owned native resources;
retain the measured backup and compact qualification receipt.
