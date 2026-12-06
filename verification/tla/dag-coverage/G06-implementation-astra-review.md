# G06 installed journey implementation review

Astra 6.2 provider peer approved the implementation and actual development
semantic evidence on 2026-12-05. Same-authoring-session technical review.

| Candidate source | SHA-256 |
| --- | --- |
| probes/G06/Consumer/Program.cs | `18781ab02c30ee4df00c72f2aa665399bc8c03070c24a8be6e5e32a9a764c52b` |
| probes/G06/Consumer/G06Consumer.csproj | `3b1f6a8f49974aa2fb3ba92d35c9258dbf741c6061b213fbc1c1b08577b0116a` |
| scripts/verification/test_dag_installed_qualification.py | `3b5ab4ac1f2c3b9ebaaa4ab58e820a2fce658b81ffd0a16941b942e0feed27f8` |

The reviewed development run uses actual twelve-package feed source
`a2706d6f1d8edc304b74f01826e687230d481dab`; its status is explicitly
development-only because consumer/harness integration is not yet committed.
The peer independently parsed all twelve package hashes and PE metadata GUIDs
(plus the consumer), ten restored cache package/output/loaded libraries per phase,
and the actual launch/manifest/receipt chain. The shared executable loads both
provider assemblies; each real route performs its own native provider journey.

PostgreSQL application PIDs: 101544, 39940, 132120. Experimental SQL Server:
118660, 78204, 54020. All six native exits are zero and joined, both owned
containers clean up successfully. The separate BCL metadata audit PID is 108340;
it is not an application recovery phase.

Four distinct runs retain their child identities, wait IDs and start timestamps.
The public direct event/Accepted, exact replay and divergent-input conflict,
typed outputs 41/42, cancellation, unavailable outputs and newly observed cold
snapshots satisfy the design. Eleven negative probes reject for their intended
reason: five per provider plus one genuine successful foreign cold stage splice.
Synthetic coherent on-disk proofs are guard controls, not native execution credit.

Earlier development failures earn no qualification. In particular PostgreSQL's
three successful processes in development-5 were correctly rejected by the
independent StartedAt comparator. The committed facade repair has its separate
exact source/control review. Clean final six-process plus metadata qualification,
provenance/note integration and final-head hosted gates remain separate.
