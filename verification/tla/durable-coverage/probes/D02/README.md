# D02 maintained qualification

Run `scripts/verification/Invoke-DurableHandoffRuntimeQualification.ps1` from a clean frozen root. Exact fixtures require 6 InMemory, 6 PostgreSQL, 6 SQL Server reused-key/handoff rows plus 30 existing recovery/coherent-load rows, all passing with no skips. Each backend factory creates separate command runtime lanes; relational actors own separate store/context objects on the same schema. InMemory shares one backing provider.

`Invoke-ColdHandoffProbe.ps1` runs seed/fault/recover in distinct application processes for two cuts on both databases. Set ORCACORE_D02_CONNECTION for a disposable database; it is never retained. Faults are caught injected before-apply/lost-reply exceptions, followed by genuine application replacement and inbox/continuation pump recovery. This is neither abrupt process kill nor database server restart. No broker resubmission is supplied to recovery.

`RunSourceControls.py --worktree <owned-clean-detached-worktree> --output <fresh-path>` challenges three actual product cuts, requires the exact six case set and intended stable assertion, adjacent passing rows, native exit1, and byte restoration. Positive six-case runs bracket controls. The stale resume append also exercises actual provider CAS rejection; existing StaleCommit independently challenges that model property.

Current execution model set is41: wait handoff7 (including fairness removal), event-timeout9, continuation lease10 and outcome15. D01's40-profile qualification remains historical on its source. Hosted qualification is D07; commissioned Astra reviews are same-authoring-session technical checks.
