# E02 retry authority and physical capacity

This finite safety model checks the seam between an E01 selected step outcome,
policy retry, physical ownership, exact pool/throttle capacity and per-instance
settlement. The [reviewed design](../ephemeral-coverage/E02-retry-capacity-test-design.md)
and [source/test crosswalk](crosswalk.md) define the correspondence. E02 does not
reimplement E01's deadline election or claim a refinement proof of the C# engine.

Run from the repository root:

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/ephemeral-retry-capacity -ModuleName EphemeralRetryCapacity
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release --filter 'FullyQualifiedName~RetryCapacityTests'
```

The existing runner records the pinned tools, source manifest, full TLC output,
exact input copies and expected violation. `profiles.json` contains 35 profiles:

| Profiles | Bounds / required result |
|---|---|
| Eight `Safety-C*-B*-*` | Capacity absent/one, budget one/two, zero/delayed backoff; all seven properties, complete exploration and deadlock checking |
| Seventeen `Witness-*` | An intentionally false `No*` invariant must fail at the ordered schedule named below |
| Ten mutation profiles | Type/reachability and the mutation's independent contract property; exactly the named violation is required |

Capacity-one normal profiles include one distinct rival; capacity-free profiles
have no rival. A rival may acquire before the victim and may keep its lease forever.
There is no FIFO or eventual-acquisition assumption. Budget-one profiles fix the
unused second outcome to success. Other outcomes independently range over timely
success, eligible failure, excluded failure and timeout. Returned/thrown eligible
failures share the model outcome; the executable tests distinguish their causes.

The state domain is one victim occurrence, at most two admitted attempts and one
rival, initial state 17, tentative mutable write 71, successful state 11 or 22 and
stale state 99. Contexts capture one stable operation ID and admitted ordinals. A
failed acquisition cannot spend retry budget. Only an eligible logical failure
with remaining budget creates the next attempt. Each admission reads committed
state, and only a selected successful attempt can publish it.

Body return, lifetime-wrapped physical completion, timeout lease transfer, policy
application, local await-using disposal, retained exact release, release-wrapper
completion and cancellation callback return are separate actions. A completed task
at transfer can release synchronously before policy evaluation; a rival may acquire
in that interval. Release-wrapper/callback ownership can outlive slot release. A
victim receipt requires all victim work to finish, while a rival may still hold the
only slot. `status` observes the adapter after its method returns; the model does
not assert that internal failure publication waits for local disposal.

`RetryCapacityContract.tla` derives authorized state/status and budget from raw
selected outcomes and applied/method-return history, capacity protection from real
admissions, and settlement from the independent union of owned obligations. The
protocol does not reuse those eligibility/receipt predicates as its guards.
`TypeAndReachability` also checks independently required internal enabledness.
`Quiet` is available only after the victim settles and any admitted rival releases;
it cannot hide an unfinished local protocol. Semantic stuttering still permits
uncooperative external work to remain blocked indefinitely.

| Ordered witness | Required reachable cut |
|---|---|
| FreeOverlap / DelayedOverlap | Ordinal two physically enters while timed-out ordinal one's body remains active; delayed variant first crosses its due boundary |
| BlockedBody / BlockedWrapper | Capacity retry fails acquisition while old body is active, or after body return with its physical wrapper still held |
| LateThrow | Retry success is applied before old body throws; completed victim retains 22 |
| FailedRetry / Excluded / BudgetOne | Retry starts from 17 after eligible failure; excluded failure and exhausted budget settle after one admission |
| Cancellation / ReadyCancellation / ResourceCancellation | Cancellation is selected in backoff, after delayed due-before-resume, or while capacity-blocked; no second admission and eventual reachable victim receipt |
| ReleaseReentry / CallbackReentry | A retry or rival acquires after slot release while the respective victim lifetime owner remains outstanding |
| CallbackOnly / ReleaseOnly | The named owner alone still blocks victim settlement while a rival holds capacity |
| RivalAtSettlement | The rival already holds its lease when the timed-out victim publishes its receipt |
| ReleaseBeforePolicy | Completed-task timeout transfer releases its lease, then rival acquires, before the victim applies retry policy |

The ready-cancellation witness is a model-level delayed due/resume race. Public C#
tests cover cancellation before due and after an actual failed capacity acquisition;
they do not claim control over every ready-queue instruction. Witnesses demonstrate
reachability, never guaranteed progress.

| Mutation | Required violation |
|---|---|
| ReplaceOperation / BudgetOnFailedGrant / RetryExcluded | `CoordinatesAndBudget` |
| StalePublication / LeakedAttemptState | `AuthorizedState` |
| EarlyRelease / BypassCapacity | `CapacityProtection` |
| DoubleRelease | `ExactRelease` after a transferred lease released and its successor acquired |
| PrematureReceipt | `SettlementSound` |
| IgnoreCancellation | `QueuedCancellation` |

StalePublication requires old return after retry success before overwriting 22.
LeakedAttemptState writes 71 before a result, exposing missing attempt detachment.
Three isolated C# production mutations additionally challenge early retained
release, replacing the retry operation ID and sharing the mutable root state.
Their exact diagnostics and passing adjacent controls belong in E02's evidence.

No fairness, liveness, arbitrary arrivals, unbounded attempts, durable leases,
external effects, process recovery, global host shutdown or ForEach item-permit
conservation is established. Resource grant plus lane admission is projected into
one `Admit` action; E04 owns grant-before-lane interleavings. Pool and exact step
throttle use the same abstract capacity ledger but have distinct executable rows.
Capacity-free empty release wrappers are projected out because Empty.RetainUntil
returns immediately; real physical work still blocks settlement. Timer mechanics
and result election are imported from E01, and host-wide quiescence remains E03.
