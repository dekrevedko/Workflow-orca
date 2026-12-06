# G02 design review

Astra 6.2 approved the revised tests-first design on 2026-12-05.
`G02-design.md` SHA-256:
`1aa641011ee87be3080e264c824a20de9be7989ec9f0d648c04a43b529c3de90`.
G01 prerequisite checkpoint is `483f10b0ea4d25ac2ef7ebe20ef414149dbae5e6`.

The first review corrected the public oracle: `DagStartResult.Conflict` contains
the key and existing/attempted definition and input fingerprints, not a winning
RunId. Read the winner independently through the persisted key owner/checkpoint,
successful handle and third root's `GetRunAsync`. A contract mismatch has its own
result variant. No production change or new model is preapproved.

Require both real absent key/by-ID paths to reach their native append gates,
both actual append calls, the loser's failed append and authoritative reread,
both host-winning orders with equal/divergent inputs across all three providers
(twelve schedules), exact ready effect and no losing stream. Cold service roots
are not fresh processes or overlapping SQL-transaction proof. Implementation,
controls and actual source evidence still need separate Astra review.
