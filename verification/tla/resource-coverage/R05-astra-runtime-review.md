# R05 runtime source checkpoint

Astra 6.2 formal, inventory and provider peers reviewed this candidate in the
same-authoring-session. Their technical approvals are not outside-session or owner
acceptance, hosted qualification, or merge authority.

The source manifest is `probes/R05/runtime-source-review.json`, SHA256
`eef388d5b3c20358eaf56262abe49e7a71b4ef77af5acf5bd96856584894c785`.
It pins 32 production/shared/provider/Hosted C# inputs relative to base
`79f991a4995e692bc169e5b665bf7656902df71a`.

Approved implementation correspondence:

- Reserve Pending before admission I/O; only its original acknowledgement promotes
  that installed handle. Claim once, compare reference and ordered version on
  retirement, and retain the exact stable operation/ordinal/deadline/full-group
  identity. No persisted dispatch bit or new public/provider schema.
- Without local clean authority, preserve original coordinates and CAS ambiguity
  before recovery entry. Revalidate W/G after actual preparation. An expired local
  snapshot still needs the atomic claim; a positive local physical owner defers it.
- Acquire the leased runtime step scope atomically before consuming Ready. The
  caller alone retains that scope through result commit/conflict. The deterministic
  injected live-scope collision proves Busy, no W/G movement, intact Ready, and one
  subsequent clean physical entry; it is not a full two-driver throttle schedule.
- Preserve original pre-entry infrastructure errors through deadline draining.
  Scope unused throttle grants to one segment and drain them on every exit. Wait
  against the original absolute deadline with representable positive intervals.
- Commit terminal-owner quarantine before parent progression. Preserve only exact
  quarantined holders during ordinary terminal cleanup. Native terminal commit
  retires local authority before its acknowledgement can resurrect it.

Development execution on the working candidate passed 29 InMemory, 21 PostgreSQL,
21 SQL Server and 20 Hosted rows. The Hosted selection includes four unsafe caller
controls, and worker XML is subordinate evidence rather than additional test rows.
Three late source faults each had native exits 0/1/0 with the intended named
assertion, full counters and byte restoration. These are development observations,
not clean-source qualification of this checkpoint.

The old clean wake-CAS fixture records both genuine same-W SQL outcomes before
either facade receives its acknowledgement. It then holds the losing acknowledgement
through the winner's physical body and durable protected StepCompleted. The live
controller provider checks that completion and no in-flight frame before releasing
the loser. Existing exact journal/release/receipt assertions remain unchanged.
An earlier diagnostic actually recorded independent-root recovery changing Held to
AmbiguousHeld at W9→10; it is retained as diagnostic evidence, not a clean release
pass. Scope is concurrent SQL CAS with ordered post-return facades.

Two final assertion-message successors retain their prior predicates and add named
timeout-ambiguity/original-deadline failures for qualification controls. Fresh clean
execution of those exact bytes, the official harness/source controls, current
metadata/packages/guards and final R08 hosted evidence remain open. Earlier compile,
fixture-lifetime and stopped draft runs have no passing credit.
