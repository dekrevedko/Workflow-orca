# Durable checkpoint and replay verification

[Orca.Durable](Orca/Durable.lean) models the single logical step visit in the
[recovery fixture](../engines/RecoveryProperties/DurableRecovery.cs). The workflow
waits for an event, retries a failed attempt after a timer, then waits again.
It finishes through either another event or cancellation at the second wait.
Both terminal paths occur **after** the authored step has committed.

## Run from the repository root

```powershell
Push-Location verification/lean
try {
    lake build
    if ($LASTEXITCODE) { throw 'Lean build failed' }
    ./Test-Traceability.ps1
    dotnet run -c Release --project ../engines/RecoveryProperties -- --lean .lake/build/bin/dagcheck.exe
    if ($LASTEXITCODE) { throw 'Durable comparison failed' }
} finally { Pop-Location }
```

Use `dagcheck` without the executable extension on Unix. The existing Lean
workflow runs this comparison. The separate [FsCheck run](../engines/RecoveryProperties/README.md)
covers generated retry delays, duplicate counts and restart locations.

## What Lean establishes

| Property | Assumptions and conclusion |
| --- | --- |
| Checkpoint recovery | Given a checkpoint phase produced by a valid prefix and a cursor equal to its fact count, replaying the ordered suffix returns exactly the same result as replaying the entire journal. This includes rejection of an invalid suffix. |
| Determinism | Any two faithful cuts of the same ordered journal agree on phase and stream version. The phase represents the modeled projection. Event order matters. |
| Commit safety | Each accepted batch compares its expected version and replays legally. A nonempty commit makes the old version stale. For any sequence of accepted batches, the journal replays to the committed phase and contains at most one authored completion. |
| Terminal outcomes | Every terminal history contains exactly one authored completion and exactly one terminal fact across the completed and cancelled alternatives. No subsequent fact is legal. There is no eventual completion assumption or liveness guarantee. |

The scope is one workflow instance, one generation, one authored visit, two
attempts and one fixed retry path. Internal `owned-suspension-recovery` and
business `root/2` produce separate step-completion facts. Only the latter
counts toward the business commitment. A named workflow outcome and a terminal
status are also separate facts. The proof does not assume that physical calls
or external effects happen exactly once.

## Production comparison

[LeanReplay.cs](../engines/RecoveryProperties/LeanReplay.cs) uses the in-memory
provider, the production checkpoint mapper and the aggregate rehydrator. It
checks 12 pairs of independent runs. One runs uninterrupted and the other
replaces the runtime before ingress, after a match, or after retry scheduling.
Each boundary covers both terminal paths and two timing/duplicate settings
(one second with one duplicate, 30 seconds with five).

The checker loads tails at version zero and at persisted checkpoints after the
first wait, after retry scheduling, and at the terminal head. For each suffix
prefix it compares stream version, status, active waits, pending resumes,
active timers, business completion count and named outcome. The business
count comes from the journal. Intermediate facts within a batch are replay
probes, not assertions that a provider exposes partial commits. The runtime
fixture also checks stable operation identity across attempts, timer and
wait identities, duplicate ingress and terminal redispatch.

The Lean CLI receives JSON arrays containing selector 17, checkpoint cursor,
expected version and ordered fact codes. Lean derives its own phase from the
prefix independently of the production checkpoint. Unknown fact shapes fail
closed. Six controls per history remove, duplicate or reorder the business
commit, retry it with a stale version, supply an incorrect checkpoint
version, or append another terminal fact. The provider also receives a stale
completion append and must return a version conflict with an unchanged journal.

The in-memory run exercises runtime replacement over retained storage. It
does not simulate database process loss or verify physical transaction
atomicity. The full execution envelope, payload bytes, loop re-entry, multiple
business visits and arbitrary user effects are outside the projection.
The [traceability table](TRACEABILITY.md) links G30–G34 to the production
entry points. [Checks.lean](Checks.lean) audits all public proofs.

## Multiple visits and database recovery

[Commit recovery](../engines/CommitRecovery/README.md) covers G35–G39.
It adds the linear workflow model, two competing drivers and database
termination at admission, completion and closure on PostgreSQL and SQL Server.
