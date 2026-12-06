# G02 — contended relational DAG creation

Design base: G00 at `d0288afb`, then the reviewed G01 checkpoint. No implementation
or execution credit yet. Review this design with Astra before the case begins.

Canonical authority is `durable-persistence-and-outbox` atomic idempotent starts
and CP-021/023/024. The public `StartOrGetAsync` result must describe the actual
persisted winner. The current provider certification exercises sequential replay
and conflicts; the contended facade fixture uses equal inputs and shared
in-memory storage. This case composes actual two-host reads and native uniqueness.

Use separate service roots and real provider connections for PostgreSQL and
experimental SQL Server, plus the same deterministic in-memory schedule as a
fast regression. Install identical immutable child/graph descriptors. Keep ready
and child pumps stopped so creation observations cannot be obscured by progression.
Use a nonempty graph with one ready node so the committed ready notice is real.

Wrap the actual event-store ports with forwarding barriers, using their actual
read results. Both hosts must observe the same start key and their distinct
proposed run IDs absent, then reach their create append before either append
proceeds. Capture each attempted run ID and successful/failed
native append outcome. Release one append, independently read its committed
winner, then release the contender; also reverse the winning host. Require the
loser to call the real provider and perform a new authoritative key/checkpoint
read after its failed append. Bound waits
and release gates in finally. Do not substitute a fake key index or fake append
result. This is contended read/append recovery, not a simultaneous SQL statement
timing test or process-kill proof.

Run equal and divergent integer inputs. Equal input returns one newly accepted
run and one accepted existing handle for the same run ID. Divergent input returns
one newly accepted run and one `DagStartResult.Conflict` with the exact key,
definition coordinates and existing/attempted input fingerprints. That public
variant has no winning run ID; derive fingerprints independently from encoded
integer bytes. A run-input contract mismatch is a different result variant.
The winner must be established from the native record, never inferred
from task completion order. Verify one start-key owner, one complete creation
journal/checkpoint, correct normalized input/fingerprint, exactly one intended
ready notice, and no losing stream/checkpoint/outbox artifacts. Compare the
winner's checkpoint bytes/version after the loser and after replay.

Dispose both roots and use a third root with the same descriptors to replay the
winning key/input, retry divergent input where applicable and reopen the winning
RunId. Equal-input schedules have no separate losing input. Re-read
durable facts through its independent provider port. A fresh service root is a
cold host test, not a fresh PID or database-server restart. Two winner orders by
two input relations across three providers means twelve schedules. G06 owns the separate
installed/public process boundary.

Include meaningful source controls: skip binding comparison on the reread;
pretend the contender created a new run; or omit the recovery reread after the
native create conflict. Each must fail its named public/durable assertion with
positive flanks. If a native failure reveals the existing error-token translation
issue seen by G01, review a repair at this call site rather than rewriting every
exception contract. Unexpected storage/codec failures must continue to propagate.

Record exact rows, provider/server versions, actual native returns, attempted and
winning IDs, checkpoint hashes and source. Obtain Astra implementation/evidence
review and commit the case before G03.
