# No look-ahead while a large DAG run fills its child slot

Base `af797ec3`. Joining a root makes 10,000 dependents ready. The first
dependent takes the only child slot and stays held. With the slot occupied,
the harness observes two discovery attempts and a separate run enters its
mapper on the same coordinator. The candidate still records one dependent
mapping. Its actual admissions are root and first dependent, and the other
9,999 dependents remain Ready. The test stops the host without draining the
fan-out.

The Release build passed with warnings as errors. The focused
`DagScheduler_DoesNotLookAheadAcrossLargeFanOut` case passed on in-memory
(28 seconds), PostgreSQL (53 seconds), and experimental SQL Server
(50 seconds). These durations include host coordination and disposal. They
are qualification timings for this fixture. The scope is observed
no-look-ahead with a held slot and other-run mapping progress under DG-P23.
The separate round-robin, stopped-lane and exact pressure conditions have
their own evidence obligations.
