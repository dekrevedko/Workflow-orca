# 1.0 issue review, 18 December 2026

The [19 December engineering review](architecture-review.md) extends this
historical triage through #120. The combined local integration suite passed 95
cases, including an issue-labelled regression for each report from #80 through
#120. The archive and endurance results below belong to the earlier revision.

**Hold the combined release.** The review covers the 17 issues open on
[the repository](https://github.com/dekrevedko/Workflow-orca/issues) at review
time. The thirteen new reports were filed against master `c5adfd01`. The source ranges cited in #80–89 and #91–92 are still present byte for byte in the
[hosted candidate](https://github.com/dekrevedko/Workflow-orca/tree/04d0f3fb8e95e8bad91e4312ffed04ec13a32299/src).
For #90, `DurableCommandRuntime.RequestStepCancellation` consults an
in-process dictionary. These observations justify targeted reproductions.
They do not independently reproduce the new reports or prove every root cause.

## Before 1.0

Start with deterministic failing tests. Run the same tests against the fix,
then against one combined candidate. Preserve previously stored workflow,
event and definition identities.

| Priority | Report | Risk and required evidence |
| --- | --- | --- |
| First | [#84](https://github.com/dekrevedko/Workflow-orca/issues/84) | Concurrent waits can own one reference and block payment ingress. Race separate instances, restart and deliver once to the sole owner. Verify rejection before a conflicting wait commits. |
| First | [#85](https://github.com/dekrevedko/Workflow-orca/issues/85) | A thrown start can later take a payment without the caller retrying. Specify the disposition of an accepted start and prove releasing the first owner cannot silently activate the rejected operation. Cover sequential submissions separately from #84. |
| First | [#80](https://github.com/dekrevedko/Workflow-orca/issues/80) and [#81](https://github.com/dekrevedko/Workflow-orca/issues/81) | A matched payment disappears at acquisition or publication. Preserve identity, typed payload and cause through both boundaries and reload. Check the first eligible step sees it exactly once, publication commits once and the lease drains. |
| First | [#90](https://github.com/dekrevedko/Workflow-orca/issues/90) | A live remote step can keep writing after cancellation. Test cancellation from the same process and a second process while the step blocks before commit. Distinguish live ownership from crash recovery. Applications still own transaction rollback and idempotency. |
| First | [#82](https://github.com/dekrevedko/Workflow-orca/issues/82) | A registry can silently run the wrong definition or throw an invalid cast. Check changed input and root state roles on both engines, original handle resolution and stored binding compatibility. |
| First | [#86](https://github.com/dekrevedko/Workflow-orca/issues/86) | A valid identifier can fail after a key is committed. Cover key, correlation route and event ID growth. Preserve exact identity and ensure any permanent rejection is observable without stranded ownership. Decide the supported boundary before freezing the API. |
| Next | [#88](https://github.com/dekrevedko/Workflow-orca/issues/88) | Concurrent compatible starts can throw. Hold the first step open across workers. Require the same handle identity for every caller, one binding and correct final accounting. |
| Next | [#89](https://github.com/dekrevedko/Workflow-orca/issues/89) | First rejection and replay can disagree. Require EventConflict for a changed envelope reusing an event ID and StartConflict for a distinct event with incompatible start input. |
| Next | [#83](https://github.com/dekrevedko/Workflow-orca/issues/83) | A supported ForEach body can throw during Build and TryBuild. Cover item-only payloads, nested branches and leased scopes, typed dispatch and structured unsupported-type diagnostics. |
| Next | [#87](https://github.com/dekrevedko/Workflow-orca/issues/87) | Parallel bootstrap can leave only one host running. Verify one journal entry per migration and successful work after simultaneous fresh and existing schema startup. A documented, enforced single-migrator deployment is a possible explicit scope decision. |
| Next | [#91](https://github.com/dekrevedko/Workflow-orca/issues/91) | The durable failure projection splits a summary at the first colon, uses a root occurrence and supplies no causes. Check the full code and item identity for one failure, ordered causes for multiple failures and agreement between snapshot and output after restart. |
| Next | [#92](https://github.com/dekrevedko/Workflow-orca/issues/92) | Mapping different thrown errors to one legacy code can change a business decision inside WhenAllOutcomes. Compare returned and thrown errors in the merge on both sides of worker replacement. Preserve stable codes without persisting live exceptions. |

The [composition contract](../../../specs/08-requirements-composition.md) distinguishes
failure propagation from inspection in an ordered merge. The other contracts include [event delivery, uniqueness and conflict priority](../../../specs/05-requirements-events-waits-timers.md),
[compatible starts](../../../specs/06-requirements-durable-execution.md),
[terminal behavior](../../../specs/04-requirements-core-runtime.md) and
[durable cancellation](../../../specs/16-requirements-durable-driver.md).
If a report cannot be reproduced, record the exact case, source and reason
for its disposition before clearing it.

## Existing candidate fixes

| Report | Evidence and remaining decision |
| --- | --- |
| [#76](https://github.com/dekrevedko/Workflow-orca/issues/76) | The [new load profile](load-profile.json) passes at 16. Keep the original unpaced DAG workload as a regression. |
| [#77](https://github.com/dekrevedko/Workflow-orca/issues/77) | Require the two-host ledger to drain after each batch. Investigate the [worker handoff timeout](handoff.json) separately. Its link to #77 is unproven. |
| [#78](https://github.com/dekrevedko/Workflow-orca/issues/78) and [#79](https://github.com/dekrevedko/Workflow-orca/issues/79) | [Packaged value and restart checks](value-probes.json) support the fixes. Retain these controls when rebuilding. |

These fixes are on candidate branches. The open draft [PR #74](https://github.com/dekrevedko/Workflow-orca/pull/74)
has an earlier snapshot. Keep it in draft while correctness issues remain.
No timing target can excuse a failed workflow, incomplete handoff or lost event.
Repeat full package qualification after the fixes are combined to avoid
rebuilding and running a separate endurance campaign for each change.
