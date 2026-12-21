# Adoption of Durable continuation grouping and worker settings

The maintainer approved adoption of both reviewed contracts against `ccfb21af`. Three independent reviewers checked the proposals. This synchronization has its own review and checkpoint. Runtime behavior, API fixtures, provider certification, issue resolution and release qualification require additional work.

## Decisions

- Adopt [bounded grouping](../../bound-durable-continuation-grouping/artifacts/contract.md), including the [verification matrix](../../bound-durable-continuation-grouping/artifacts/verification.md). Use eight workers, three records per visit, four extra records per pump and eight per ordinary read by default. Require negotiated support on the selected store. Retain single-head fallback, independent attempts and PR-080 compatibility proof before old and new participants overlap.
- Adopt [worker policy](contract.md), the [operator table](configuration.md) and the [evidence plan](verification.md). Preserve the shipped 64-command default, tighter shared and single-command follow-up limits, provider time for durable retry decisions and the complete immutable duplicate-registration check. A different event failure limit is a conflicting repeat. Keep grouping on the outer options. The default caller batch is 100 and can be reduced or raised independently of the ordinary read cap.

## Coverage

The [source map](../../../../docs/normative-source-map.md) lists all eleven additions and AC-682–692. The [previous inventory](pending-openspec-provenance-2026-12-21.md) and [grouping predecessor](../../bound-durable-continuation-grouping/artifacts/pending-openspec-provenance-2026-12-21.md) remain immutable. Only the eleven pending rows move to synchronized, each with matching canonical and delta block hashes. Preserve the other 349 rows, 17 canonical capability directories and 109 active change capability directories.

| Capability | Grouping | Worker policy | Numbered documents |
|---|---:|---:|---|
| [Developer-facing surface](../../../specs/developer-facing-surface/spec.md) | 1 | 1 | 10, 16, 17 matrix |
| [Durable persistence and outbox](../../../specs/durable-persistence-and-outbox/spec.md) | 2 | 1 | 06, 10 |
| [Durable runtime](../../../specs/durable-runtime/spec.md) | 2 | 3 | 06, 16 |
| [Management and querying](../../../specs/management-and-querying/spec.md) | 0 | 1 | 09, 15 |

The reverse sweep included every canonical capability, all numbered sources and the authoring companion. Documents 11 and 12 cover operational constraints and acceptance. Resource, governance, observability and quality dependencies retain existing contracts except for the explicit numbered amendments. Documents 01–05, 07–08, 13–14 and 18 require no change to authored semantics, messaging, identity, composition, examples, phasing or terminology. The authoring companion declares no host options. No other capability changes, purpose edits, removals or replacements. All eleven headings are new and belong to the open adoption tasks. No previously closed requirement is reassigned.

The [reversal fixture](../../../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/durable-grouping-host-policy-canonical.json) pins the exact before and after text with reverse edits for four capability files, eight numbered documents and the source map. Keep this evidence when implementation begins.

## Provenance

- record rows: 360
- record bytes: 95,345
- record SHA-256: `a1beee0cc131ada33735026abb0be0959799524bbcf028568a981ba86fefb86c`
- synchronized operations: 282
- pending canonical operations: 0
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: yes

| State | Count |
|---|---:|
| `Synchronized` | 282 |
| `SupersededByApprovedSuccessor` | 48 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 0 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 30 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 109
- record bytes: 8,852
- SHA-256: `ee97dfa6f8c813238834fe1b8c9d9beb26d855e072d3be11452c1312a6e4fd6c`
