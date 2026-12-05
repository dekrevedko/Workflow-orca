# DAG observer unsubscribe and pending notice cleanup

Base `1c3ea6aa`. The shared cleanup test commits a DAG admission with two
live observers. Unsubscribe with the other observer's host identity leaves
the full operational pressure snapshot unchanged. Unsubscribe with the
owning host removes exactly one active observer and pending addressed notice.
The departed recipient can still claim unaddressed progression hints. The
second observer's notice, retained child work, live claims and poison evidence
are verified by the same scenario.

The Release build passed with warnings as errors. The existing
`DagObservers_CleanExpiredNoticesButRetainClaimsPoisonAndBusinessWork` case
passed on in-memory, PostgreSQL and experimental SQL Server. This adds the
explicit unsubscribe proof for DG-P17. Recovery after process loss with
unaddressed progression hints still belongs to the crash qualification.
