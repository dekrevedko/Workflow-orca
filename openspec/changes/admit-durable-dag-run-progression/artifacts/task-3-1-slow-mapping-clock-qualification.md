# A slow DAG mapper leaves the run turn available

Base `1ffc8601`. The shipped coordinator admits a first child while
another node starts mapping and blocks. After the first admission's
turn releases, a separately identified request acquires and releases
a real provider lease. The child completes and the provider commits its
join while the mapper is still blocked.

The test advances only the provider clock by more than 15 seconds and
past the first probe turn's hard deadline. A second independent real
lease is granted with a newer fence and released. Neither probe admits
the held node. After releasing the mapper, the workflow succeeds with
typed output 18. The durable tail contains exactly one admission for the
held node, its bytes contain 18, and the child stream has one start fact.

The Release build passed with warnings as errors and the
`DagScheduler_SlowMapperHoldsNoTurnAcrossProviderDeadline` case passed
on in-memory, PostgreSQL and experimental SQL Server. This verifies the
slow-mapper and independent-join portions of DG-P14 and DG-P19.
Continuous short-turn renewal and retained-receipt retries through an
actual version conflict and capacity deferral remain separate cases.
