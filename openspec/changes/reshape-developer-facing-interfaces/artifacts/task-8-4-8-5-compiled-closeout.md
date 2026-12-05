# Compiled durable child protocol and DAG progression

The reshape ledger closes Tasks 8.4 and 8.5 on the compiled behavior and
boundary evidence through source checkpoint `36cfba33`. The approved run contract was activated at
`89e3b18` after the atomic four-heading transition. The source checkpoint
and approval lineage are recorded in the
[owner's source evidence](../../admit-durable-dag-run-progression/artifacts/task-2-4-3-1-source-evidence-closeout-2026-11-15.md).
The [Task 8.10 catalog](task-8-10-compiled-acceptance-map.md) maps the
developer-facing acceptance criteria and checkout-bound verification.

## Task 8.4

| Obligation | Compiled evidence |
| --- | --- |
| Internal versioned child protocol and exact access | `Hosting_ConsumesOnlyTheExactDurableBridgeCandidate` and `DagConsumer_IsTypedCastFreeAndContainsNoInventedChildProtocol` enforce the exact shipped member boundary and codec-free authoring and mapping surfaces. The packed DAG journey uses the public run handles. |
| Child identity, committed input, typed result and lineage | `DagFacade_MixedOutboxAndPrivateLineageSurviveProcessRestart` asserts the run ID as root and parent on the real child start, projection and checkpoint. The [healthy handoff cases](../../admit-durable-dag-run-progression/artifacts/task-3-1-healthy-child-handoff-qualification.md) derive the identity independently and certify one start and join through five process cuts. |
| Exact direct resultful dependency set and detachment | The [shipped detachment case](../../admit-durable-dag-run-progression/artifacts/task-3-1-dependency-detachment-qualification.md) exercises the strict shipped runtime view with mutable typed values, a resultless prerequisite and an unrelated committed output. A mutation in one mapper does not change the next mapper's value or the committed output. The linked adapter harness exercises malformed output dictionaries. The compiled facade and package tests exercise actual mapping and the application-visible scope. |
| Eager declared-type materialization, null and exception policy | The [dependency decoding cases](../../admit-durable-dag-run-progression/artifacts/task-3-1-dependency-output-qualification.md) reject an unreadable unused direct output before invocation and preserve present-null through the child start. The [mapper policies](../../admit-durable-dag-run-progression/artifacts/task-3-1-mapper-exception-qualification.md) distinguish mapper-thrown cancellation, a synthetic out-of-memory fault and host shutdown. Canonical integrity and child checkpoint tests separately exercise malformed protocol data. |
| Cancellation with occupied child admission | `DagScheduler_PublicRemoteCancellationRetiresLiveLane` issues public cancellation on another host and proves that the role-independent child pump keeps the original slot until the joined terminal outcome. |

## Task 8.5

| Obligation | Compiled evidence |
| --- | --- |
| Dependency readiness and one immutable input | `DagFacade_TypedDiamondAndParkedAdmissionSurviveProcessRestart` holds two competing completion appends and observes one dependent-ready transition and admission after both joins. The child starts once with the committed input, and the resultless prerequisite has no output. |
| Eligibility, captured limit and receipt reuse | Provider cases cover parked slots across replacement, authored admission order, late result rejection, and repeated ownership after [a changed version](../../admit-durable-dag-run-progression/artifacts/task-3-1-retained-receipt-version-qualification.md) or [full capacity](../../admit-durable-dag-run-progression/artifacts/task-3-1-retained-receipt-capacity-qualification.md). |
| Unified outbox and restart | The compiled AC-613 and AC-614 mappings combine child start, continuation, event and lifecycle delivery on one store. The healthy handoff and addressed observer process tests qualify the admission, join, acknowledgement and terminal observation cuts. |

The full provider and scheduler qualification freeze remains Task 3.1 of
`admit-durable-dag-run-progression`. Its Task 3.2 governs registry promotion.
