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

Both providers pause on the checkpoint write. On SQL Server, the trigger
checks the inserted rows for the `checkpoint` family in `orcacore_workflow_records`.
The controller restarts the same container, drops the test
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

The stream races and process cuts forward the event-store interface only.
They exercise unmanaged streams at epoch zero. Both drivers may enter the
same step in these version-conflict tests. Managed grant exclusion requires
the [separate ownership checks](../../../openspec/changes/serialize-workflow-instance-execution/artifacts/writer-audit.md).
This exercise excludes host discovery, lease takeover, inbox, projections and start deduplication.
It covers process death with retained database storage. It does not qualify
machine power loss, failover, arbitrary workflows or exactly-once external
effects. Physical calls can repeat before their result commits. The proof
applies to the abstract model. The provider comparisons are bounded tests.

## Direct inbox and transactional outbox

Use the same commands with an optional final `--delivery` argument to run
just the direct-input checks. A provider batch conditionally moves a received
input to Applied, appends a fact and checkpoint and creates one stable
outgoing record. Stale stream and stale inbox preconditions are tested
separately. Both providers pause after outbox insertion. The SQL Server
trigger checks for the `outbox` family in the same transaction.
A database kill during the open transaction must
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

At the current stream version, a transition requiring Applied while the
record is Received must return a workflow concurrency conflict. The probe
checks both state-only and fingerprinted transitions. It also checks that
a conditional write to a missing identity cannot create a record. Each
rejection must preserve the journal, checkpoint, inbox and outbox.

## Continuation takeover

The default run also covers takeover. Pass `--takeover` for that slice.
The first claimant runs in a child process on each database. The controller
kills it only after it reports the expected ID, payload and attempt. One client
checks for early reclamation, then two clients compete at the exact boundary. After
retry and a third claim, both old generations must fail release, retry,
dispatch and poison operations. Both successful dispatch and permanent poison
are tested, including immutable detail. Memory abandons the first claim.
The caller timestamp stays at the Unix epoch. The test sets provider time
on isolated stores, including the child, in milliseconds from that epoch.
The first claim starts at 0. Reclaim fails at 4,999 and races at 5,000.
Retry is claimed at 5,001 and a terminal record still rejects reclaim at 20,000.
The subsequent stream races use fresh stores and ordinary provider clocks.

[Takeover.lean](../../lean/Orca/Takeover.lean) models claim generations and
settlement. The [TLA+ model](../../tla/Takeover/Takeover.tla) adds one owner
loss and at most three generations. Progress requires weak fairness of
expiration, reclaim and finishing. In the model, expiration enables replacement
and a newer claim fences the old attempt. The implementation also rejects
expired dispositions before replacement, covered by the [claim tests](../../../tests/OrcaCore.ProviderCertification/ClaimDispositionTests.cs).
