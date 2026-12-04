# Public DAG cancellation, occupied slots and evaluation lanes

`DagScheduler_PublicRemoteCancellationRetiresLiveLane` tests DG-P15 and the
live-lane portion of DG-P20 and DG-P23. One scheduler owns a parked child and
a blocked speculative mapper. Another DAG host invokes public cancellation.
The role-independent host claims and dispatches the real child cancellation,
then claims and holds the resulting child join. The child has terminated,
but the parent run remains cancellation-requested and the original child
still occupies its slot until the join commits.

The cancel and join claim cuts each report one internal DAG claimed notice
and zero claimed observer or external notices. The join commits and its
exact claim reaches Dispatched. The other node has no committed input or
child. On the first host, the active and retired gauges move from `(1, 0)` to
`(1, 1)` as a healthy run enters mapping beside the still-live retired mapper.
The healthy run succeeds before the retired mapper is released. Both worker
threads exit and the gauges return to `(0, 0)`. A later dispatcher visit leaves
the complete cancelled-run journal unchanged.

`DagPressure_ClassifiesAllOutboxStatesByLane` also refreshes the stuck-run
projection at a controlled observation cutoff. It observes four stuck runs,
then admits a last ready node to leave three. A second refresh at the same
cutoff preserves the cleared run with both children authorized. The raw
counts and BCL gauges agree, including the event count, checkpoint count
and zero checkpoint lag.

Both focused Release cases passed on in-memory, PostgreSQL and SQL Server.
