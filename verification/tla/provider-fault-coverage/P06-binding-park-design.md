# P06 continuation binding and recovery

This is a current-package companion to the separate preview-to-fresh-store cutover.
It exercises the public PostgreSQL provider, event-ingress facade, empty definition
catalog and hosted continuation loop. It does not migrate preview data, invoke an
internal pump, infer commit outcomes, or qualify a release/deployment.

The controller verifies all twelve archive identities at the named producer and
restores seven product packages into a fresh external consumer cache. Each of ten
role processes is bound to its parent-observed PID, start, nonce, arguments,
consumer SHA/MVID, deps/runtimeconfig bytes and actual installed library paths,
SHA/MVID. The complete installed closure is explicitly loaded for measurement;
the receipt separately records naturally loaded assemblies. This is identity
evidence, not a claim that every role executed every library.

For each arm a seed reaches one typed business wait before loops begin, drains
earlier continuations/lifecycle publications, and stops. A separate ingress-only
process accepts an exact directed event without driving the instance. Independent
SQL requires an Applied inbox row, the original wait/event/payload match, a Running
projection, an unchanged V2 checkpoint, one fresh Pending Continue and a pending
InstanceResumed publication. The worker's public outbox decorator first awaits the
actual native claim, then holds the unchanged returned record. The controller
verifies the entire committed frame differs only by that record's state, positive
attempt and exact native lease. Readiness and claim arrival order is unrestricted.

The empty catalog must reject the exact public definition reference. A worker
without that version must return the continuation as Retryable. Every observed
claim must have one successful matching mark, with consecutive attempt numbers.
The Applied inbox, route revisions, checkpoint, journal, registered fingerprint,
other outbox rows, sequences and author ledger must stay unchanged. The
controller stops the worker after observing its first mark and accounts for
any additional pump ticks before shutdown.

Earlier P06 evidence recorded a VersionBinding park and poisoned inbox when
the worker lacked a version. Those observations belong to the earlier builds.
A conflicting registration in the shared PostgreSQL catalog now fails before
the worker starts. The durable recovery suite separately exercises a conflicting
local fingerprint.

The compatible arm consumes the original matched wait once, records one typed
resume/output, settles the original Continue, and completes the same instance.
Lifecycle dispatch is deliberately absent at the claim barrier. A separate normal
host drains lifecycle rows after the worker stops; an unstarted cold host reads
the same typed output without changing any row or author entry. The terminal
direct-target route revision advances once; other routes remain unchanged.

Native frames include all 28 tables and three sequences, including empty
relations, under one read-only repeatable-read transaction. The controller
checks the registered definition against the original start event and plan.
Sixteen negative controls challenge the claim, catalog, unexpected park,
route, inbox, checkpoint, retry, author ledger, compatible completion and
loaded package identities. Each altered record must fail its named assertion
and the original must pass again. All ten role processes must join normally.
Every failure path attempts child shutdown and database cleanup. A passed
qualification receipt is written only after cleanup succeeds.
