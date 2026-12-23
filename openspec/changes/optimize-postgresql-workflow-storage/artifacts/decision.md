# PostgreSQL qualification decision

**Retain the deployed implementation.** The [protocol](protocol.md) required independent gains and bounded regressions. None of the alternatives cleared both, so no combination or rollout is eligible. This completes the comparison. It confers no production qualification on a candidate.

| Trial | Evidence | Reason to withhold |
|---|---|---|
| Authority batch | [Paired traces and append split](writes.md) | 12 fewer Execute calls, unchanged commits, first large Windows client CPU +23.08%. |
| Prepared new key | [Reservation test](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlConditionalStartTests.cs) | Identical empty result for retry and conflict. No authorized earlier decision or call saving. |
| Ordered prefix | [Plans and timings](selection.md) | Hot median +39% and mixed slowdown. |
| Complete per-stream seek | [Raw reference comparisons](selection.json) | Flat median more than triples. |

Production and migration sources are byte-identical to 80b9f231. Keep existing SQL, APIs, installation roles, lock order, clock sampling and lifecycle boundaries. No configuration, data rewrite, migration, downgrade, new mixed-worker combination or PR-080/084 overlap is introduced. Do not deploy the patch. A future experiment must prove overlap or drain and fence all incompatible owners, reconcile ambiguous effects against exact identity and committed receipts, then restart on the known-good build. Never rewind the database to roll back code.

## Validation ledger

- Independent review checkpoints cover [planning and adoption](baseline.md), controls at 2330512a, write trials at 106e2554, and [selection and recovery](selection-controls.md) at 0fe2583b. Strict change validation and the canonical gate use the unchanged synchronized record. All trials used local Docker. Timing screens under shared host load cannot establish deployment performance.
- PostgreSQL Release partitions passed 212 certification, catalog, race, response fault, owner, storage and worker cases, one prepared-start case and 263 remaining provider cases including installation, restart, claim, recovery and DAG. The complementary filter excluded the eight named classes already run. A final 21-case repeat included the new cancellation test and amended polling tests. These overlapping totals are not additive. The runner separately listed four process worker entry points and the explicit resize diagnostic. The latter passed 1/1 in explicit mode. Process worker entry points are launched by their controllers.
- Durable including DAG passed 423, Acceptance 44, Ephemeral 739. The new control evidence guard passed. Initial Core was 454 passed, three failed. It exposed missing storage AC tags, implicit test delays and SQL Server version 4 keys. This phase adds the AC-694 and AC-696 checks and explicitly clocks the PostgreSQL polls. The full catalog recheck then reached AC-695. SQL Server owns conversion and AC-698, its remaining poll and ordered-key generation. Recheck Core there before joint sign-off.
- The unchanged OpenSpec 2.4 whole-corpus baseline still flags the earlier storage isolation delta and persistence spec. This change qualifies neither SQLite nor an RC. Keep active evidence and links available until a separately reviewed archival refreeze.
