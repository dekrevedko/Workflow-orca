# E00–E08 supplied review and follow-up

The owner supplied a separate review of `8e49d57b` on 2026-11-28 and authorized
durable D01–D07 work on the existing durable branch. This record preserves its
conclusions without rewriting historical evidence or claiming owner acceptance
of an unresolved merge-policy choice.

The supplied reviewer reported no blocking defect, their own clean integrated
snapshot at master131cfbd0, a warning-free Release -warnaserror build,691 ephemeral
and408 core passes,322 Infrastructure guard passes and two unconfirmed missing-feed
checks, and seven resource-grant profiles with exact expected results. The other
209 profiles and hosted ephemeral workflow were not executed by that reviewer.
Those observations are supplied review evidence, not fresh executions by this
authoring session. The original case archives and later D00 baseline remain tied
to their own actual cuts.

| Finding | Accepted scope or action |
|---|---|
| F1 — behavior/API scope | Accepted as a factual correction: E04/E06 include runtime conformance repairs and a public CausationEventId getter, not only verification. PR/release summaries must say so. The durable null-cause gap at the supplied cut is real. D01 addresses it and records persistence/legacy behavior in §13.4 and prerelease material through its reviewed amendment. This classification is not an assertion that the owner accepted merge policy. |
| F2 — review provenance | Accepted as a factual limitation: prior Astra gates were commissioned in the same authoring session. Their historical stage names do not establish a review outside that session. New records label such gates same-session technical peer review. The owner has been asked asynchronously whether an external review is required before merge; no answer is inferred and no merge is authorized by this record. |
| F3 — carried model results | Accepted. The216 profiles ran at5292f94b; merge qualification used a narrower explicitly selected721-input compatibility record, not byte identity of every broad runner input. Do not relabel that as an execution at8e49d57b. Durable closeout will run its required profiles on the actual final candidate; shared-code changes require affected ephemeral requalification as well. |
| F4 — normative bookkeeping | Track the missing ephemeral-continuation-ownership source-map row and acceptance-reference linkage as documentation follow-up. D01's new capability receives an explicit crosswalk and numbered DR/AC owners. Changes to old pinned numbered text need an approved successor projection; do not edit immutable E06 approvals to conceal the correction. |
| F5 — runtime assumptions and notes | Record next-selected-fiber attribution as whole-instance fault attribution, current exact block-reference ownership as an implementation assumption, and ResourceGrantObserved as a test-only lane hook. A copied execution state or changed hook ownership requires renewed review. Parallel/ForEach child timeout joining is a user-visible conformance repair and belongs in prerelease notes. No new safety defect was established by the supplied review. |
| F6 — evidence weight | Accept the repository-cost concern. Preserve the already hashed archives, use compact new packets and avoid duplicating complete source/name tables. Hosted artifacts and lean committed indices are separate options at D07; do not remove referenced evidence silently. |
| F7 — parallel checkout | Keep the primary Task3.1 worktree untouched. New work uses X:/oc-durable-tla-plan; master synchronization composes shared guard/provenance changes at coherent checkpoints rather than overwriting parallel edits. |

“Source-qualified locally”, “hosted CI green”, “same-session technical review” and
“owner/external merge approval” are separate facts. The original E00–E08 Complete
labels describe the scoped local plan, not a hosted publication or merge gate.
The supplied reviewer permits opening a PR but does not certify unexecuted CI or
resolve F2 for the owner. No release or merge is performed by this record.
