# Mapper exceptions and host shutdown

`DagScheduler_ClassifiesMapperFaultsAndHostStop` exercises the DG-P08
exception policy through the shipped scheduler on in-memory, PostgreSQL and
SQL Server. It drives three separate runs.

- A mapper throws `OperationCanceledException` while its host is running.
  The journal records `DAG_INPUT_MAPPING_INVALID` and terminal failure, with
  no admitted input or child stream.
- A mapper throws a synthetic `OutOfMemoryException`. The coordinator logs
  that exact exception against the run. The next mapper attempt is gated
  while the fixture observes the original ready journal and absent child.
  Releasing the retry yields one admission and one child start with value
  `31`.
- The scheduler host stops while the mapper remains physically blocked.
  After the mapper is released and its thread exits, the ready run's journal
  is unchanged. A replacement host maps and admits it once, and the child
  starts from the committed input `32`.

All three branches exercise provider-backed decisions. The synthetic
exception establishes the catch policy without inducing memory exhaustion.
