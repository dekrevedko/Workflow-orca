# Moving from a preview to the 1.0 line

`1.0.0-rc.1` is published as a prerelease; stable `1.0.0` remains pending. The initial RC1 policy uses a fresh PostgreSQL schema and a fenced cutover. No automatic preview-store migration, mixed-version writer compatibility, cross-version restore or rollback of new-format data to an old reader is qualified.

1. Inventory the current package versions, database, workflow and DAG definition IDs and versions, accepted inputs and external effects. Keep the exact old artifacts and definitions needed to operate the old store.
2. Stop ingress, fence and stop all old writers, and preserve and verify a backup and its cut. Preserve the old store for rollback. Do not let old and new writers share the same state during cutover.
3. Provision a fresh schema for RC1 and deploy the same `1.0.0-rc.1` package version across the selected OrcaCore closure. Retain definition versions needed by any supported nonterminal work. Reconcile the interval after the backup cut before reopening ingress.
4. Exercise access controls, alert delivery, backup/restore, failure recovery and any managed failover in the actual environment before relying on it. The local drills are bounded reference evidence.
5. Roll back only to the fenced old store using its matching old packages and definitions. Reconcile new admissions and effects before switching. Restoring the new store into an older version is not a qualified rollback path.

The optimized RC1 PostgreSQL provider can write shared governance rows that the earlier unpublished RC1 builds cannot read. Do not roll back an optimized store to either of those builds. For the full cutover policy and evidence, see the [acceptance checklist](v1-acceptance-checklist.md#initial-postgresql-cutover-policy), [RC1 operations](releases/1.0.0-rc.1/operations.md#what-changed) and [compatibility](releases/1.0.0-rc.1/compatibility.md).
