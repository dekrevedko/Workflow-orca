# E01 source, contract and executable crosswalk

Requirements: [runtime adversarial verification](../../../openspec/specs/quality-and-verification/spec.md#requirement-runtime-concurrency-and-identity-invariants-have-adversarial-coverage),
[deadline verification](../../../openspec/specs/quality-and-verification/spec.md#requirement-deadline-and-operation-identity-semantics-are-executable),
[timeout authoring](../../../openspec/specs/workflow-authoring/spec.md#requirement-workflow-wait-and-step-timeouts-have-distinct-authoring-scopes),
[original business errors](../../../openspec/specs/workflow-contracts/spec.md#requirement-workflow-success-projections-and-output-waits-are-typed),
[typed output](../../../openspec/specs/management-and-querying/spec.md#requirement-typed-committed-root-state-and-output-are-queryable).

Source paths are under `src/OrcaCore.Engine.Ephemeral/Execution/`. Test methods are
in the compiled `Execution/StepDeadlineElectionTests` partial fixture unless noted.
All properties are checked together in normal Safety; each mutation checks type/
reachability plus its own named property. A wrong failure never earns mutation credit.

| Obligation | Source/action boundary | Runtime assertion and qualifying control |
|---|---|---|
| AE01 types, path exclusivity and internal enabledness | `StepAttemptDecision.ObserveAsync` vs pre-observation wrapper path; `FinishPhysical` cannot precede its own observer/hook/notification return | `BusinessElector_CannotFinishItsPhysicalTaskBeforeItsOwnTimeoutHook` (return/throw) vs `TimerHeldHook_AllowsBusinessLoserToFinishWithoutPublishing`; model types raw visits/election sequences and checks an independent NeedsInternal predicate |
| AE02 immutable election | `Elect` gate returns retained winner; ghost election sequence records each actual election | `TimelyChildMarker_SurvivesExpiredTimerBeforePhysicalWrapperCompletes`, existing root WorkCompletionPending schedule; OverwriteWinner must fail ImmutableElection |
| AE03 both directions of eligibility | `Elect` samples UTC only with no retained winner; oracle independently derives first decisive raw visit | 54-row `SuppressedTimer_ObservationAloneElectsCauseAndPublication`; StrictGreaterExpiry and PrematureTimeout each fail DeadlineEligibility. A before-deadline timer-only visit leaves election open |
| AE04 selected cause / wrapper fallback | `WaitForResultAsync`: pending decision plus completed wrapper triggers guarded Elect; original fault/cancellation can propagate only on the result path | Four `CompletedWrapper_IsJudgedAtFallbackObservationNotTaskCompletion` cases, existing two timely fallback rows and two held-hook wrapper rows; WrapperBypassesElection is isolated to timer's entered hook and must fail CausePreserved on that fallback transition |
| AE05 authorized marker and downstream work | Adapter `ExecuteStepAsync` checks decision, awaits successful physical task, then publishes detached successful state; failed paths do not commit that marker | 54 public matrix rows assert exact root/branch/item failure location/occurrence, successful marker 99, original error identity or timeout with null InnerException, forbidden Then/Return/merge counts; PublishLosingMarker fails AuthorizedPublication |
| AE06 one timeout dispatch / post-hook notification | First deadline elector exits gate, enters synchronous timedOut hook, returns, then TrySetResult; another contender may observe retained Deadline | Existing wrapper-gap rows assert pending then timeout; two business-loser rows additionally count one dispatch. RepeatTimeoutHook is restricted to fallback during an entered timer hook and must fail SingleTimeoutDispatch |
| Backwards UTC, executable-only | Adapter timer callback uses OnTimer's remaining duration to Change same timer; deadline stays absolute | `BackwardUtc_RearmsEarlyTimerAgainstOriginalAbsoluteDeadline`: UTC −2 seconds, early callback requests 3 seconds, start still pending; original deadline produces precise timeout and settlement remains pending until real body release |
| Late physical work, boundary only | Body result or throw after timeout is observed but cannot replace chosen failure; lifetime receipt stays outstanding | Existing `TimeoutKeepsPhysicalOwnershipUntilLateReturnOrFailure`; `SettlementReceiptTests.LogicalTimeout_DoesNotSettleBlockedPhysicalWork` (six shape/retention rows) compare code, message, exception-type text, location, occurrence and causes before/after late IOException; no capacity-ledger claim until E02 |

## Reachable cuts and abstraction limits

Raw visits and history flags are passive observers. The winner field is just
Result/Deadline in the actual helper; payload/cause and first-visit oracle are ghost
state. A visit finding an existing winner records abstract time but production does
not read UTC then. The fallback's check of pending notification and later gate entry
are combined: if notification arrives in between, the already-elected winner makes
that fallback a harmless retained-winner visit. No first election is omitted.

An early callback rearms only if it observed an undecided election and returned a
remaining duration. There is one timer actor and at most two calls; arbitrary
overlapping physical timer callbacks are outside the finite bound. The normal model
permits absent timer delivery and an externally held hook/body/wrapper forever.

`Consume` combines the helper verdict and adapter publication at the logical
observation boundary. Actual WaitForResultAsync can return true before physical
completion; the adapter then awaits physicalAttempt before committing state. The
combined result action requires physical completion. C# WorkCompletionPending tests
assert pending start/output before release, checking the omitted interval. Timeout
consumption can precede physical completion. A losing success still returns its
physical marker, whereas a losing throw returns default from ObserveAsync; neither
has publication authority. The model abstracts that unused physical payload.

Production timedOut starts CancelAsync without awaiting its handlers. A blocked
user cancellation handler is not the synchronous pre-notification gap. Direct tests
construct the real helper with an explicitly held synchronous hook to exercise that
cut; shutdown/handler physical ownership remains E03.

Witnesses preserve ordering with flags for completed physical work and fallback
inside the entered hook, due-timer observation before physical return, and the raw
first decisive source for timer-first late throw. Mere coexistence of those states
would not demonstrate their required order. Mutation guards isolate the requested
fault from unrelated paths; they do not restrict the normal specification.

The C# StrictGreaterExpiry and WrapperBypassesElection probes modify only the helper
in a separate detached checkout, run the actual compiled tests, then restore its
original bytes. They are intentional negative controls, not product defects. No
production source change is part of E01. No liveness, retries, leasing, external
effects, whole-engine correctness or unbounded refinement proof is inferred.
