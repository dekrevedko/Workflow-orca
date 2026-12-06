# G09 implementation-entry review

The commissioned Astra 6.2 formal and provider peers approved exact design
`G09-created-at-design.md` SHA-256
`79591418528736e99b5c5360c7418d7e72e5cb869784e63bce94659cd10ef348`
and area-plan pointer SHA-256
`309e9925e9764dbc71c47e5db3cb7dcf22520b101e911c3b7181b4e35205be10`
for implementation entry. These are same-authoring-session technical reviews.
Entry code remains `96914199`, with freshly fetched master `7d125ce0` integrated.

Both peers approve the two nullable persisted provider DTO properties, coherent
legacy pair recovery at captured W, normal complete-pair checkpoint/suffix cost,
zero-version and restricted unbound semantics, original creation across both
continue-as-new writers, backwards recorded clocks, and the explicit absence of
automatic terminal-row migration. Complete modern checkpoint pairs retain the
existing intact-selected-writer trust assumption. No forged-pair authentication,
global retention contract or routine replay-from-genesis claim is introduced.

Existing DU-010/011/012/013, DU-042 and canonical durable-runtime captured-position
requirements support this conformance fix; no new business requirement or separate
OpenSpec activation is necessary. Actual implementation, two-member API baseline,
old-reader/JSON/native provider compatibility, mutations and hosted qualification
remain separate evidence gates. Existing G06 public StartedAt checks stay intact.

The independent inventory peer identified one additional test-adapter copy path:
`FakeWorkflowEventStore.CloneCheckpointWrite` must preserve the fields alongside
the two production manual clones. The existing inherited
`CheckpointUpsert_RoundTripsFullRuntimeState` runs against Fake, InMemory,
PostgreSQL and SQL Server and can be extended for exact ticks and offset without
adding another test identity. Fake qualification remains distinct from the three
production providers. The old aggregate loader, mapper and continue-as-new tests
are compile-excluded; their presence is not executable evidence. The existing
continue-as-new projection certification manually supplies writes and cannot
replace tests of the actual engine writers.

Maintain live source/API/package/declaration/test registries and all transitive
Python/PowerShell pins after the implementation. Preserve the 866 retired
dispositions and all earlier frozen receipts/attestations. The G07 full Durable
selection and explicit provider selections must account for actual newly compiled
names; never relax exact cardinality or count new skipped rows as execution.
