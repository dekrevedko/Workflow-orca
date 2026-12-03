# A short DAG admission turn renews while a remote join queues

`DagScheduler_RenewsShortTurnWhileRemoteJoinQueues` adds the composed DG-P14
case. A scheduler holds its actual admission append just before storage. A
role-independent host finishes the parked root through event ingress. Its
`ChildJoin` takes a durable place in the provider queue behind the admission
fence. The journal still contains only the root admission and no join.

The test advances the provider clock four seconds before each of two real
renewals. Both extend the soft expiry on the original fence without changing
the hard deadline. The journal stays unchanged while the append is held. The
admission then commits and releases its fence. The same queued owner and
request receive a newer fence at the same queue position, and the root join
commits after the admission. The independent node is mapped once and the run
succeeds after both children finish.

Release passed on in-memory, PostgreSQL and SQL Server. The
[slow-mapper case](task-3-1-slow-mapping-clock-qualification.md) separately
covers join progress while the scheduler is evaluating without a lease.
