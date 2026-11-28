# E02 source, contract and executable crosswalk

Requirements: [retry and timeout scopes](../../../openspec/specs/workflow-authoring/spec.md#requirement-workflow-wait-and-step-timeouts-have-distinct-authoring-scopes),
[stable operation identity](../../../openspec/specs/workflow-contracts/spec.md#requirement-step-operation-identity-is-stable-and-opaque),
[executable deadline/identity semantics](../../../openspec/specs/quality-and-verification/spec.md#requirement-deadline-and-operation-identity-semantics-are-executable),
[exact owner parking](../../../openspec/specs/runtime-resource-governance/spec.md#requirement-saturation-parks-the-exact-owner),
[exact step throttles](../../../openspec/specs/runtime-resource-governance/spec.md#requirement-hosts-may-cap-concurrent-step-body-execution),
[observable physical settlement](../../../openspec/specs/management-and-querying/spec.md#requirement-ephemeral-physical-settlement-is-independently-observable).

Execution symbols below are under `src/OrcaCore.Engine.Ephemeral/Execution/`;
governance symbols are in `Governance/ResourceGovernanceCoordinator.cs`. All seven
new declarations are in compiled
`tests/OrcaCore.Engine.Ephemeral.Tests/Ownership/RetryCapacityTests.cs` (61 expanded
rows). No legacy excluded fixture gains credit and no new production test seam is
introduced. The callback/release-owner and exact-release cases are explicitly
internal component tests of real lifetime/coordinator APIs, not public facade flows.

| Obligation | Source / model cut | New executable evidence |
|---|---|---|
| RC01 structure and required internal enabledness | Adapter lane, `StepAttemptDecision`, `EphemeralInstanceLifetime.RunAsync`; model separates body, physical wrapper, transfer, policy, method return and independent lifetime exits; `NeedsInternal` checks local work rather than relying on `Quiet` | Physical wrapper holds and actual returned task references in T02/T04; model checks types and internal enabledness with deadlock detection in all eight normal profiles |
| RC02 one occurrence and budget only on eligible logical failure | `ExecuteStepAsync` TryEnterStep precedes context/deadline; `BlockForRetry` retains LogicalOperationKey and stores RetryAttempt; `IsRetryEligible` rejects `SFE-TYPE-` failures | T01/T02/T06 assert same instance and exact operation ID, admitted ordinals 1/2 and input 17; T02 holds failed-grant and wrapper cuts; T06 covers budget one/two, zero/delay, returned/thrown/timeout and budget-two excluded/success controls. ReplaceRetryOperation C# mutant must fail every T01 operation comparison |
| RC03 detached input and authorized committed state | Root `CoreWorkflowValueCodec.Detach`, branch local deserialization, selected-success ReplaceState only; contract independently derives marker from successful applied outcomes and checks every captured input | T01 writes 71 in place in the first context, then late 99 return/throw before/after winner; root/branch/item retry starts 17 and ends 22. Before-winner root cut also reads live StateObject; CopyState is labeled published snapshot, not live authority. ShareMutableRootAttempt C# mutant must fail eight root rows with retry input 71 while 16 child rows pass |
| RC04 physical capacity protection | `GovernanceLease.RetainUntil` awaits the actual lifetime-wrapped task including WorkCompletionPending(PhysicalAttempt); `ReleaseAfterAsync` releases after it completes, including swallowed late fault | T02 (pool/throttle, zero/delay, return/throw) proves no retry entry at failed acquisition and body-return/held-wrapper cuts; T03 proves distinct rival cannot enter before old wrapper releases. EarlyTransferredRelease C# mutant fails T07 active-slot assertions before physical release |
| RC05 exact single release | Coordinator gate, TryGrant and Interlocked guarded exact lease Release; transferred Dispose cannot release successor | T07 real pool/throttle component asserts 1 before old wrapper, 0 after release, successor 1 after repeated old Dispose, another acquisition rejected, 0 after successor disposal; model DoubleRelease requires transferred old release plus a held successor |
| RC06 victim terminal differs from physical settlement | Lifetime WorkLease owns callback/physical/release work separately; WorkCompletionPending(CapacityRelease) follows slot decrement | T01 completed output with old attempt held leaves receipt pending; T03 settles cancelled victim while rival still executes. T04 awaits actual physical/cancel/release tasks to isolate callback or release wrapper as the final victim owner; slot is already released and rival holds it while receipt remains pending, then victim settles with rival active |
| RC07 queued cancellation fences physical dispatch | Public `RequestCancellationAsync` selects Cancelled; retry/resource continuation rechecks live owner; availability only permits a recheck | T05 public cases cover capacity-free delayed eligible failure before due plus pool/throttle zero/delay retries after failed acquisition; cancellation remains selected after advancing a day, releasing old body and actual settlement, with exactly one invocation and marker 17. T03 adds distinct rival with no FIFO assumption |

The T identifiers correspond to method names:

| ID | Method | Expanded rows |
|---|---|---:|
| T01 | `FreeRetry_PreservesCoordinateInputAndWinnerAcrossLatePhysicalReturn` | 24 |
| T02 | `GovernedRetry_CannotEnterUntilOldLifetimeWrappedTaskSettles` | 8 |
| T03 | `CancelledRetry_DoesNotStealRivalCapacityAfterOldReturn` | 4 |
| T04 | `CapacityReleaseAndCallback_AreIndependentFinalSettlementOwners` | 2 |
| T05 | `PublicCancellationOfQueuedRetry_PreventsAnotherPhysicalAdmission` | 5 |
| T06 | `RetryBudgetAndEligibility_ChangeOnlyAtAnEligibleLogicalFailure` | 16 |
| T07 | `ExactTransferredLease_ReleasesOnceAndNeverDebitsItsSuccessor` | 2 |

T04 uses a real accepted victim lifetime, real cancellation scope/parent CTS and
real capacity coordinator. It holds a callback registered by the physical body,
unregisters without blocking on disposal, separately holds physical and release
WorkCompletionPending observers, and observes the actual tasks. The rival lease
is held throughout final victim settlement. It does not claim this internal
orchestration is a fully public end-to-end cancellation flow; T01/T02/T03/T05
supply the complementary authored facade evidence.

## Atomic boundaries and limits

E01 outcome selection is input to `Select`; time and exception payloads are not
re-expanded. A timely outcome requires body return and policy waits for the real
physical wrapper. Timeout transfer can precede body/wrapper completion, or consume
an already finished wrapper. `syncTransfer` then requires exact release before
policy application, matching the synchronous path of async ReleaseAfterAsync.
A rival can acquire the freed slot before policy applies; the ordered witness
records release then rival admission then Apply, rather than mere coexistence.

Ordinary await-using disposal is combined with same-lane method return in
`FinishMethod`; the next attempt cannot admit before it. `status` is the
post-method-return observation. Actual FailInstance may publish an internal failure
before await-using disposal; no assertion about that omitted interval is claimed.
The success-state oracle derives from Apply while status derives from method
return, and the model records both boundaries separately.

The exact capacity decrement and release-wrapper completion are deliberately
separate. A rival or retry can acquire in between. Empty governance releases are
omitted from capacity-free layout because Empty.RetainUntil does not await the
physical task; the real physical obligation still gates the victim receipt.
GovernanceWaitStarting is used only as failed-acquisition evidence; it occurs
before WaitDepth accounting and is not treated as proof of a stable queued count.

Resource acquisition occurs outside the execution lane in the real resume path.
This model combines grant and lane admission, excluding grant-before-lane races
owned by E04. The ready cancellation witness uses delayed backoff and crosses
BackoffDue before cancellation; this is model-level coverage, not a claim that
T05 controls the real ready-queue cut. Normal profiles permit backoff/resource
continuation wrappers to remain owned after work resumes; actual wrapper returns
are external actions. Their union independently gates settlement.

The [README](README.md) records all profile targets, finite bounds and excluded
progress claims. Witness traces show reachable orders; no physical return,
callback return, timer delivery, FIFO service or guaranteed completion is assumed.
Host-wide shutdown belongs to E03. No runtime defect or production repair is
asserted by E02's negative controls; each is an isolated intentional mutation.
