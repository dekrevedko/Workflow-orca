# Authored order with one available DAG child slot

Base `6356c6d2`. The shared scenario seeds two ready roots before starting
the coordinator hosts. Each configured host reads the ready run while the
first authored mapper is blocked. The later mapper can return immediately.
The first child holds the only admission slot and each host reads the
updated checkpoint while the later mapper has yet to run.

After release, the persisted input admissions are exactly ordinals 0 and 1
in that order. Each persisted child stream has one start fact. The test
allows both hosts to map the same eligible node while requiring a single
committed admission. Production provider initializers run before the seed
so the graph and scheduler use the same real schema.

The Release build completed with warnings as errors. Both one- and two-host
cases of `DagScheduler_AdmitsSimultaneousReadyRootsInAuthoredOrder` passed
on in-memory, PostgreSQL and experimental SQL Server. The exact test-source
crosswalk and strict OpenSpec validation passed. This qualifies simultaneous
readiness in DG-P22. The relational case where a lower ordinal becomes ready
after a higher mapper has already prepared its input remains open.
