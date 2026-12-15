# DAG and durable execution verification in Lean

See [durable recovery](DURABLE.md) for checkpoint recovery, replay and committed outcomes.

See [phases 25–29](DELIVERY.md) for transactional delivery, failover, structured
deadlines, cross-provider histories and the mutation gate.

The models cover graph validation, scheduling, child joins, replay and lease fencing.
Graph validation follows
[DagRunValidation.GraphNodes](../../src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunValidation.cs).
It adds no production dependency. Lean uses repeated ready-node removal. The C# validator uses
indegrees and a queue. Only the accept/reject decision is compared.

See [phases 11–16](PRODUCTION.md) for the independent review, production trace
checks, FsCheck histories, database restart tests, linearizability and mutation gate.

## Run locally

From this directory, use Lean and Lake matching [lean-toolchain](lean-toolchain) and a
.NET SDK compatible with [global.json](../../global.json).

```powershell
./Test-Traceability.ps1
lake build
dotnet run --project Compare -c Release -- .lake/build/bin/dagcheck.exe
```

On Linux and macOS omit the executable suffix. The [Windows CI job](../../.github/workflows/lean-dag.yml)
runs these commands. When upgrading Lean, update the release checksum in that workflow too.

## Phase 1 · Graph validation

Row i lists the direct dependencies of node i. For example, `[[1], []]` means node 1 must
precede node 0. An edge points from a dependency to its dependent. A cycle is a nonempty
path from a node to itself. The empty graph is valid.

[Orca.Dag.validate_iff](Orca/Dag.lean) proves that the executable validator accepts a finite
list of rows exactly when both conditions hold.

1. Each row contains distinct, in-range natural numbers and excludes its own ordinal.
2. The graph has no cycle.

For soundness, every edge increases the position in a checked order. A cycle would force
a position to be smaller than itself. For completeness, count each node's strict ancestors.
This count increases along every edge in an acyclic graph. A remaining node with minimum
count is ready, so the algorithm can always remove a node until none remain.

[Checks.lean](Checks.lean) runs examples and checks the theorems' transitive axiom dependencies
against propositional extensionality, quotient soundness and classical choice.
The ancestor count is used only in the proof.

### Graph comparison

[Compare](Compare/Program.cs) sends one JSON graph per line to the Lean executable and
constructs a production DagRunGraphV1 with the same rows and valid metadata.
The corpus covers every adjacency matrix for zero through four nodes, including self-loops,
in ascending dependency order, plus nine five-node examples. These include repeated and
out-of-range ordinals, unsorted dependencies, and disconnected components.
Expected result for this corpus is 66,076 agreements with 577 accepted and 65,499 rejected.

The comparison is bounded evidence for C# conformance. The proof covers the Lean function.
Negative ordinals fall outside the natural-number input format and cause a CLI input error.
Node metadata is held fixed.

## Runtime verification

The fixed comparisons cover phases 1 through 5. See the [adversarial review](REVIEW.md)
for the mutation results, a reducer discrepancy and the separate host checks. The runner starts the executable with
`--runtime` for the second pass. Each JSON line is an integer array beginning with
a phase number. The remaining fields encode the model input. Each reply is a single
array of results. [Compare](Compare/Program.cs) fails on missing, malformed, extra or
different results and checks the corpus sizes.

### Phase 2 · Scheduler

[Scheduler.lean](Orca/Scheduler.lean) models admission after the run, plan, version,
and mapping receipt have been validated. Only a running DAG with a positive limit
can select a node. The lowest Ready ordinal must have successful dependencies.
Authorizing a valid input occupies exactly one additional slot within the limit.
Both StartAuthorized and CancellationRequested occupy slots. A previously prepared
mapping failure can be recorded at capacity without starting a child. The invalid flag
belongs to the lowest Ready node. `admitPrepared` also checks the receipt ordinal,
so a higher stale receipt cannot authorize the lower node.

[SchedulerRecovery.cs](Compare/SchedulerRecovery.cs) tries every Ready candidate in
54 three-root snapshots against the production reducer. The cases test ordinal priority
and run state with available capacity. Some cancellation snapshots deliberately retain
Ready nodes to challenge the barrier. Dependency and capacity rules are proved in Lean
and illustrated by examples. The comparison does not invoke the asynchronous mapper
or admission service. See [DurableDagAdmission](../../src/OrcaCore.Durable.Hosting/Dag/DurableDagAdmission.cs)
and [DagCoordinator](../../src/OrcaCore.Dag.Hosting/DagCoordinator.cs).

### Phase 3 · Child joins and cancellation

[Join.lean](Orca/Join.lean) takes an authoritative child fact after binding and origin
validation. It models one admitted occurrence, including independent, owning-DAG and
legacy cancellation evidence. A matching duplicate after cancellation observes the
existing result and leaves the journal unchanged. Conflicting output is rejected.
The legacy rule permits either of two previously persisted cancellation classifications.

[JoinCases.cs](Compare/JoinCases.cs) uses reflection to call the hosting assembly's
private Join and ValidateJoined methods. It checks 20 first joins and 270 replay cases,
including cancellation between commit and replay. First joins and barriers use the
production reducer. This tests classification and validation. It does not execute
the coordinator's delivery, fault handling, acknowledgement or outbox paths.

### Phase 4 · Durable transitions and checkpoint recovery

[Recovery.lean](Orca/Recovery.lean) projects the eight record kinds onto run identity,
version, time, dependency rows and node states. It constructs canonical changes and
proves that replay from a prefix gives the same result as replaying the whole stream.
Other proofs cover version continuity, terminal state preservation, cancellation and
admission. In particular, a newly Ready lower ordinal blocks a higher prepared admission.

The runner links the same [reducer source](../../src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunStateReducer.cs)
as the providers. It compares 544 distinct histories, including 109 accepted and 435
rejected. On accepted histories it serializes and restores every nonempty prefix
using the provider checkpoint codec, replays the suffix and compares final checkpoint
bytes. Lean assumes a faithful checkpoint. Payload encoding, arbitrary malformed
wire records and database crash consistency are outside the proof.

### Phase 5 · Concurrent owners and fences

[Fence.lean](Orca/Fence.lean) models serialized decisions on one run with fresh
requests at the head of the queue. Time is measured in seconds. The model uses
five-second leases and a fifteen-second hard deadline. A fresh append assumes a
valid mutation with the correct purpose, run and expected version. Only one ticket
can write at a given state. After a write or replacement, that ticket cannot write
again under any modeled sequence of actions. An exact operation receipt is a read-only
replay and may still be returned to an old owner.

[FenceCases.cs](Compare/FenceCases.cs) runs 131 two-owner traces through the linked
[store rules](../../src/OrcaCore.Provider.Abstractions/Dag/Internal/DagRunStoreRules.cs).
It compares the token, active owner, stream version, clamped time, expiry and reply
after each operation. The harness checks lease coordinates, queue sequence and
deadlines against the request and provider state. Lean predicts the outcome code
and append version, including replay of the first receipt after a newer commit. Cases cover contention, renewal, expiry boundaries, clock rollback,
forged ownership, delayed release and receipt replay. This projection omits queue
fairness, provider transaction isolation, physical concurrency and eventual progress.

### Phase 6 · Fresh cancellation and receipt replay

[Cancellation.lean](Orca/Cancellation.lean) specifies the shared provider write
gate. An exact operation retry returns its original version, even after turnover.
A changed fingerprint conflicts. A new barrier requires a valid turn and Running
state. This closes the empty-change loophole described in the earlier review.
The V1 reducer still accepts previously readable histories. Writers should upgrade
together because an older writer can still commit the extra barrier.

The cancellation certification tests cover a prior barrier, a barrier followed
by a fault and a fault with no barrier. From the repository root, run the
in-memory case and both Testcontainers suites with Docker available.

```powershell
foreach ($name in 'OrcaCore.ProviderCertification','OrcaCore.Providers.PostgreSql.Tests','OrcaCore.Providers.SqlServer.Tests') {
    dotnet test "tests/$name/$name.csproj" -c Release --filter "FullyQualifiedName~DagCancellation_RejectsFreshBarrierOutsideRunning"
    if ($LASTEXITCODE) { throw "$name failed" }
}
```

### Phase 7 · Traceability

[TRACEABILITY.md](TRACEABILITY.md) maps requirements to theorem declarations,
production methods and test evidence. Run `./Test-Traceability.ps1` from this
directory. It checks names and the axiom audit list. Review the meaning of each
link when semantics change. When archiving the OpenSpec change, move the affected
references to the canonical specifications.

### Phase 8 · Integrated histories

[Execution.lean](Orca/Execution.lean) composes creation, turns, scheduling,
cancellation, child joins, atomic terminal closure and checkpoint recovery.
[ExecutionSafety.lean](Orca/ExecutionSafety.lean) proves properties by induction
over reachable states and arbitrary finite action lists. Replay agrees with the
snapshot, recovery is read-only, and consumed or replaced turns cannot write.
Admissions respect ordinal priority, dependencies and capacity. Each logical
child joins at most once. Its saved outcome survives cancellation and recovery.
Terminal states persist and a successful run requires all nodes to succeed.

[Examples](Orca/ExecutionExamples.lean) exercise takeover at expiry, successful
and failed runs, duplicate and conflicting facts, and checkpoint cuts. The model
assumes a fixed positive capacity, fresh requests at the head of the queue, valid
child binding, serialized decisions and a faithful journal. Operation fingerprint
checks and poison reconciliation are treated separately in phases 6 and 4.
Logical commit counts do not limit physical invocations.

### Phase 9 · Distributed checks

The [TLA+ model and commands](../tla/dag-execution/README.md) cover packet
delivery, expiry, lost acknowledgements, crash and restart with two owners.
The Linux job checks safety, progress under explicit fairness assumptions
and four expected counterexamples. It uploads the TLC reports and traces.

### Phase 10 · Reproducible differential testing

After the fixed comparison build, run from this directory.

```powershell
dotnet run --no-build --project Compare -c Release -- .lake/build/bin/dagcheck.exe --seed 123 --cases 1024
dotnet run --no-build --project Compare -c Release -- .lake/build/bin/dagcheck.exe --seed 7 --cases 8 --negative-control
```

Each case generates a graph, a journal history and a two-owner lease trace.
[RandomCompare.cs](Compare/RandomCompare.cs) uses up to six nodes, structured
histories with version mutations, and lease actions with non-monotone time.
CI runs 512 triples each for seed 123 and the workflow run number plus 10,000.
Keep the revision and SDK with a failing seed. The generator can change.

A disagreement fails the run and prints the seed, original input, reduced input,
observations and replay command. The greedy reducer removes edges, nodes or
complete actions while preserving the first differing field or decision. Lease
steps keep their original identities. An acceptance disagreement on a history
reports the first record rejected by the rejecting side.
The negative control deliberately inverts graph expectations and succeeds only
if the discrepancy reproduces on the empty graph. Early generated runs exposed
a lease model error. Retrying a live request returns the same grant without
extending it. Retrying at expiry is stale. Both are now fixed regression traces.

## Scope

Lean checks the model theorems. The finite comparisons test how closely production
behavior agrees on those inputs. Neither establishes full C# equivalence. The runner
compiles private provider sources directly and references the hosting assembly.
Production projects have no dependency on Lean or this runner.
