# Addressed DAG wake after observer process loss

`DagFacade_AddressedObserverSurvivesProcessDeath` exercises DG-P12 on
PostgreSQL and SQL Server. A public waiter subscribes to a run with a parked
child. Its attributed checkpoint count is two after the initial read and
registration recheck. Two virtual eight-second timer advances each cause a
real successful provider renewal at the unchanged cursor, with the same
host and subscription identities. The checkpoint count stays at two.

A separate host completes and joins the child through real event ingress.
The observer delivers the addressed notice and is held before its durable
acknowledgement. The waiter is held at its third checkpoint read, so the
subscription remains live. The database holds the terminal result `42` and
the addressed notice is still claimed when the parent kills that process.

The replacement boot sends a ready-claim request with its own recipient
identity. At an effective claim time beyond the original lease, that identity
cannot claim the old notice. With the same claim time, the original recipient
is a positive control and reclaims the same notice and payload at the next
attempt. The replacement public wait returns the committed terminal result
with one checkpoint read and zero subscriptions.

The timer advances drive observer renewal, while the provider clock runs
normally. The replacement claim experiment holds observer maintenance to
keep the old notice available for the recipient check. Existing
`TerminalWait_ReturnsAuthoritativeSnapshotAcrossRegistrationCuts` covers
all registration recheck orders, and the
[observer qualification](../../bound-dag-observer-admission/artifacts/qualification.md)
covers provider-clock expiry and cleanup separately.
