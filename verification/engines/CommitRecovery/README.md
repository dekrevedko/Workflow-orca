# Durable commit recovery

Run from the repository root with the pinned Lean and .NET SDKs. The two
database commands require Docker with Linux containers. Each invocation owns
its disposable database. The harness accepts no external database address.

```powershell
Push-Location verification/lean
lake build
./Test-Traceability.ps1
$lean = if ($IsWindows) { '.lake/build/bin/dagcheck.exe' } else { '.lake/build/bin/dagcheck' }
foreach ($provider in 'memory','postgres','sqlserver') {
    dotnet run -c Release --project ../engines/CommitRecovery -- $lean $provider
    if ($LASTEXITCODE) { throw "Commit recovery failed for $provider" }
}
Pop-Location
```

## Contract

[Multi.lean](../../lean/Orca/Multi.lean) models a started linear run of
arbitrary finite width. An atomic decision compares the expected stream
version with the current version. Admission and completion advance by one
event each. Closing commits two events together. Interrupted writes that
roll back leave the prefix unchanged. A lost reply after commit preserves
the new prefix. These are assumptions about storage, tested below.

For any action list the committed visits form a duplicate-free ordered
prefix. A closed run contains every visit exactly once and stays closed.
A competing write at the previous version fails. Resuming a suffix from
the prefix state gives the same result as uninterrupted folding.
Completion is conditional. A run may stop making progress.

## Executable checks

The three-step .NET workflow encodes order in state as 0 → 1 → 12 → 123.
Each provider runs six two-driver schedules. Both drivers finish the same
physical step before either appends. Each driver wins once per visit. The
winner pauses after commit until the loser receives a version conflict.
The harness checks that intermediate prefix before allowing the next write.
This controls append order and does not require simultaneous database calls.

Each relational provider also runs 21 cases across admissions at versions
1, 3 and 5, completions at 2, 4 and 6 and closure at 7. Versions denote
the expected head before the append. Each case starts a new worker process.

| Cut | Intervention | Expected recovery |
| --- | --- | --- |
| Before | Kill the worker before sending the append, then kill the database | Previous committed prefix |
| Staged | Install an after-write trigger, observe the server sleeping in the open transaction, kill the database and stop the worker | Previous committed prefix |
| After | Kill the worker after provider success before the driver gets the reply, then kill the database | New committed prefix |

PostgreSQL pauses on the checkpoint row and SQL Server on the workflow
state document. The controller restarts the same container, drops the test
trigger if installed and uses fresh connections. PostgreSQL requires fsync
and synchronous commit. SQL Server uses a user database with delayed
durability disabled.

At each cut the harness fingerprints the serialized checkpoint and ordered
journal before disruption and compares them after restart. It compares
Lean's predicted version, business value, terminal flag, in-flight flag
and visits with provider observations. Journal replay checks lifecycle
metadata. A position marker has no step path, so the admission cursor is
checked separately against the next ordinal. The first admission can be
interrupted with just a start event. The fresh driver resumes by instance
ID, checks operation identity on repeated calls, then redispatches a closed
run and requires unchanged evidence. Three negative controls per schedule
alter a recorded conflict or duplicate closure, change a visit and omit
a visit. Lean must reject all three.

The probe forwards the event-store interface only. This exercise excludes
host discovery, lease takeover, inbox, projections and start deduplication.
It covers process death with retained database storage. It does not qualify
machine power loss, failover, arbitrary workflows or exactly-once external
effects. Physical calls can repeat before their result commits. The proof
applies to the abstract model. The provider comparisons are bounded tests.

## Direct inbox and transactional outbox

Use the same commands with an optional final `--delivery` argument to run
just the direct-input checks. A provider batch conditionally moves a received
input to Applied, appends a fact and checkpoint and creates one stable
outgoing record. Stale stream and stale inbox preconditions are tested
separately. PostgreSQL pauses after outbox insertion and SQL Server after
state document mutation. A database kill during the open transaction must
preserve all four prior observations. Memory skips that append.

In the other cut the controller observes provider success and withholds it
from the recovery path, simulating a lost reply before restarting the database.
Both cuts resubmit the same batch. The harness compares each prefix against
[Delivery.lean](../../lean/Orca/Delivery.lean), replays the input with equal
and conflicting fingerprints, claims the original bytes and verifies final
disposition. No network acknowledgement fault or external delivery is claimed.
[AtomicDelivery](../../tla/AtomicDelivery/AtomicDelivery.tla) assumes a single
input and at most one crash. Weak fairness of enabled operations is required
for completion. The omitted, leaked and repeated writes must violate atomicity.

One diagnostic differs. For a direct state-only transition requiring Applied
while the record is Received, the PostgreSQL provider throws its specific
missing-envelope InvalidOperationException. Memory and SQL Server return a
workflow concurrency conflict. The test records that difference and requires
unchanged durable state in both cases. The normal engine requests Received
and also supplies routing evidence. This isolated probe does not establish
a failure in the routed engine path.

## Continuation takeover

The default run also covers takeover. Pass `--takeover` for that slice.
The first claimant runs in a child process on each database. The controller
kills it only after it reports the expected ID, payload and attempt. One client
checks for early reclamation, then two clients compete at the exact boundary. After
retry and a third claim, both old generations must fail release, retry,
dispatch and poison operations. Both successful dispatch and permanent poison
are tested, including immutable detail. Memory abandons the first claim.
These are provider calls with supplied timestamps, independent of host polling.

[Takeover.lean](../../lean/Orca/Takeover.lean) models claim generations and
settlement. The [TLA+ model](../../tla/Takeover/Takeover.tla) adds one owner
loss and at most three generations. Progress requires weak fairness of
expiration, reclaim and finishing. Expiration enables replacement. An old
attempt is fenced by a newer claim, not by time alone.
