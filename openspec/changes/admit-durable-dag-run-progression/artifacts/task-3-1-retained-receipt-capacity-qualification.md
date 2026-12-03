# DAG admission retry under a full run

`DagScheduler_RetainsReceiptAcrossCapacityDeferral` exercises DG-P19 with
three hosts on each certified store. The first scheduler holds the admission
of its mapped higher-ranked node before forwarding the provider turn request.
A role-independent host joins the root, allowing a second scheduler to admit
the two newly ready, lower-ranked nodes. Both reach durable waits and occupy
the run's two slots. The second scheduler stops before either slot is freed.

The first scheduler then obtains a real turn at the observed full version and
releases that exact fence without changing the journal. The higher-ranked node
remains ready and has no committed input. When the role-independent host frees
a slot, the first scheduler commits the original mapped input of `13`, starts
one child, and has still called the mapper only once. Completing the remaining
children yields a terminal public snapshot.

The fixture observes the acquired version, occupied slots, matching fence
release and unchanged journal. These exercise the scheduler's capacity
deferral path. The direct bridge test in the
[captured child-turn qualification](task-3-1-captured-child-turn-qualification.md)
also asserts the returned `CapacityDeferred` value.

Release passed on in-memory, PostgreSQL and SQL Server. The warnings-as-errors
build, source inventory guard and strict validation for both active changes
passed.
