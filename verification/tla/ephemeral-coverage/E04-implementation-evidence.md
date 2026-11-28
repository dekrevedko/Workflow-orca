# E04 — implementation working record

2026-11-27. Status: in progress; not qualified or finally reviewed.
Branch `codex/ephemeral-tla-coverage-plan`, design checkpoint `dece83a7`, master
`2e1afcc2f70e71e6554074a785984c8ccb64b121`. Gate design and independent approval
are `E04-resource-grant-test-design.md` / `E04-astra-design-review.md`.

Three actual implementation defects have deterministic compiled red → green evidence:

* Resumed event was removed before resource admission. Two repeated four-row runs
  each fail both contended pool/throttle cases with `missing` instead of
  `payload-retained`, and pass both uncontended controls. Moving removal after
  successful governance acquisition makes all four pass.
* Timer rollback can recreate an equal-text resource FiberBlock on the same fiber
  for a different exact named step. Two repeated tests dispatch victim B via old A's
  grant while B's own capacity-one holder is still active. Capturing the exact fresh
  FiberBlock reference and checking identity rejects the stale continuation. The
  actual public Delay/Parallel/throw-once-predicate retry schedule supplies reachability;
  no unsupported public WhenFirst policy is used.
* Old off-lane producer cleanup can remove a newer map-held grant on the same fiber.
  Two repeated tests observe B's count fall 1 → 0 while its post-transfer consumer
  is held. Moving map cleanup to that owning lane callback's finally fixes this.
  Disposal failure is captured there and reported afterward on the original
  `:release` boundary, preserving a preceding authoritative resume exception.

Current five declarations / sixteen expanded cases in
`Governance/ResourceGrantAuthorityTests.cs` pass (local
`.codex-run/ephemeral-e04/authority-02.trx`). These include eight live/failure/public
cancel/public terminate queued-grant cases using a real earlier sibling lane owner,
and two deliberate post-transfer observer failures that return unused capacity and
publish selected failure code/message. Acquired observations capture the actual
execution token passed to the queue; Transferred counts distinguish the scheduler
terminal fence from the inner adapter's redundant terminal return. The sibling
ignores cancellation until its controlled release.

Only internal observation aids were added: read-only coordinator snapshot and
optional Acquired/Transferred observer outside governance/visibility locks. Defaults
are null. No public API was added. T02 now waits for actual WaitDepth accounting
instead of treating GovernanceWaitStarting as proof that depth was incremented.

Raw red/repeat logs and TRXs, per-stage original source and exact test copies are
under ignored `.codex-run/ephemeral-e04/` and `red-inputs/{event,block,cleanup}/`.
Final controls must restore each repaired statement against the final fixture and
retain distinct expected diagnostics; raw historical reds are not final tree evidence.

Pending: independent model/contract and ordered witnesses/controls; source/test
crosswalk; inventory/task/package provenance maintenance; master recheck/checkpoint;
full ephemeral/guard regression; isolated final production controls; portable archive,
final Astra review and closeout commit. No claim is made that E04 is complete.

Required carry-forward: public EventEnvelope exposes no causation ID although the
canonical step-context requirement mentions it. These cases assert exposed metadata
and payload only. The plan assigns contract/surface reconciliation to E06 before
area completion. Broader timer rollback payload/producer composition also belongs
to E06. E05–E08 remain pending under the automatic sequential owner authorization.
