# E02 independent design review

**Approved for implementation on 2026-11-27 by Astra 6.2 (`gpt-6.2-astra`).**
I reviewed the E02 design before implementation on branch
`codex/ephemeral-tla-coverage-plan`, HEAD `11c87c20310923c8b548a997a8e70e8bfb718024`,
with master `a8c89472d3f87c550b8489eebdb546d29893562b` integrated. At sign-off the
working tree contained only the new design. Its SHA-256 was
`878c8a26d2a50328217fd9dc608d770a5063fe5f9e46fe29811c9bbd0c30027f`.

I traced admission, retry selection and detached publication through
`ExecuteStepAsync`, `BlockForRetry` and the resource continuation. I checked
`GovernanceLease.RetainUntil` against the lifetime-wrapped physical task and
the release observer against the coordinator's actual slot decrement. The design
permits a governed retry or rival to enter after that decrement while cancellation
dispatch or the release wrapper still holds the victim's settlement open.

The revised design adds a returned ineligible failure and a timely success under a
two-attempt budget. Its committed-state oracle derives the expected marker from the
selected outcome and admitted trace. The two ownership component schedules await the
actual cancellation or release task to isolate the last owner while a rival retains
its grant. Existing compiled tests receive credit for their observed assertions.

Approval covers the proposed finite safety model and deterministic test schedules.
The model consumes E01's selected verdict, projects out the empty release wrapper in
the ungoverned layout, and checks a single victim occurrence with at most two attempts.
The competitor has no FIFO or eventual-admission guarantee. Implementation, traces,
compiled results and retained evidence require a separate review.
