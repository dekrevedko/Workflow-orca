# P06 PostgreSQL cutover rehearsal

Use the published NuGet.org OrcaCore 0.1.0-preview.4 packages from
97dcd79ef070f47d37ee8697458a3f59a7706772 and privately packed
1.0.0-rc.p06 packages from 2bb5e46ce964c5ad7247fdd9de79038a7040ef0b.
Restore the same consumer source twice outside the repo with separate empty
package caches and the entire OrcaCore package closure mapped to its intended
source. Verify the exact archive versions and repository commits, source and
package hashes, and match actually loaded consumer assembly bytes to their
restored package DLLs. Compare preview DLLs with the publication receipt. Keep
the 1.0.0-rc.p06 feed private. The 1.0 checklist owns cutover policy.
The durable runtime defines bound-definition diagnostics and
durable-persistence-and-outbox defines migration-journal digest checks.

Run in a disposable PostgreSQL 17 instance. Give the preview and candidate
writers separate non-admin logins, databases and owned schemas, with explicit
database CONNECT grants and no inherited default CONNECT. Keep administration
out of the worker connection configuration. Prove both valid writers are
denied CONNECT to the other's store while their own login still works. Drain a
durable workflow and a typed two-node DAG through the preview public facades
and hosted engine. Observe terminal results, bound IDs, a drained logical
outbox, and no unresolved work before stopping the worker.

For each deployment fence, disable login, terminate existing sessions of that
verified login in the isolated store, await zero eligible sessions, and show a
new login is denied. A preview-role held transaction writes a dedicated fence
marker. NOLOGIN alone must leave that existing session alive. Omitting session
termination must fail the fence predicate with the exact remaining session.
Then apply termination and show the unfinished transaction rolled back and its
writer cannot commit. Assert prepared transactions are disabled and none exist.
Hash the drained preview durable tables and schema backup, verify the backup
catalog, and retain the matched preview store for rollback. Exercise rollback
before candidate admission by fencing the candidate and lifting only the
preview fence, reopening the original IDs and outputs through preview.4.
Fence preview again before candidate admission. The initial candidate schema
has zero application tables and gets its own migration journal and IDs.

For candidate binding rejection use package-only runs with hosted workers off.
Before candidate admission, stage two structural workflow definitions with
the same identifier and version. Require the production registry startup to
report WorkflowDefinitionRegistrationConflictException with zero author calls
and an unchanged native frame. A single compatible catalog passes the same
preflight. Corrupt the migration digest in the isolated candidate store and
require the actual provider initializer to fail closed. Compare the complete
logical table frame before and after the attempted startup. Restore the
original digest and prove real compatible startup. After admitting and draining
the candidate workflow and DAG, register structurally changed definitions
with the same IDs and versions in a separate process. Submit the original
workflow start intent and reopen the original DAG run. Require the typed
workflow start-key conflict identifying the original binding and typed DAG
definition mismatch with the original identity and fingerprint. Check that
the incompatible process executes no author callbacks, including Init, steps,
output and DAG mapping, and leaves the logical durable frame unchanged. Check
the same operations with the compatible bindings and prove the author
witnesses fire on a compatible fresh admission. This covers the tested API boundary with worker admission disabled.
The engine's intentional parking of a missing registered runtime binding is a
separate path.

Rehearse a drained same-version restore after candidate admission. Fence the
source worker, retain a schema backup with the candidate package and definition
identities, restore into an independent empty database with a separate
restricted login, and verify the native durable frame and original bound
outputs before starting any restored worker. Record that the fixture's source
was already drained and compare the still-fenced source frame to verify no
admitted suffix after the backup. P07
owns recovery with admitted work. Compare actual fingerprints and loaded
packages in both versions. No general claim of cross-version store
compatibility follows from the tested fresh-store deployment.
