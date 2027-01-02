# Synchronization of the waiting failure rule

[Reviewed adoption](post-gate-amendment.json) adds CR-083 and AC-713 with the one [capability amendment](contracts.md). Relative to the [pending checkpoint](pending-openspec-provenance-2027-01-01.md), one row moved from `PendingAddition` to `Synchronized` and gained its canonical hash. The other 391 rows are unchanged. This checkpoint changes no product source, and the declared table still has 16 rules.

## Targets

The source map pairs `state-driven-runtime` with the CR requirements in Document 04. All 17 canonical capabilities and every document in the source map were considered.

| Target | Result |
|---|---|
| `openspec/specs/state-driven-runtime/spec.md` | One requirement with nine scenarios appended. Purpose and earlier requirements unchanged. |
| `docs/specs/04-requirements-core-runtime.md` | CR-083 added directly after CR-082 |
| `docs/specs/12-acceptance-criteria.md` | AC-713 added after AC-712 |
| `docs/normative-source-map.md` | One section added |
| `quality-and-verification` | Not changed. AC-713 verifies one runtime rule, and the existing [independent coverage requirement](../../../specs/quality-and-verification/spec.md) already governs its tests. |
| The other 15 capabilities and numbered documents | Not changed. A search of `docs/` and `openspec/specs/`, without the archive and review records, for transitions, diagrams and statements that join waiting with failing found no text that lists the exits from `Waiting` or excludes this one. CR-030 lists only the exits from `CancellationRequested`, which this rule keeps. |
| Guides | Not changed. None describes this transition. Task 4.1 checks them again. |

## Related rules

CR-083 relies on rules that stay as written. This table classifies the rules in the numbered documents that decide when a failure ends the instance, what wins over it and how the result is published, as the [source map](../../../../docs/normative-source-map.md) requires.

| Reference | Document | Class |
|---|---|---|
| CR-083 | 04 | Owning rule |
| CR-014 and CR-014a: step failure, retained branch failures and failure details | 04 | Dependency |
| CR-018: workflow deadline | 04 | Dependency |
| CR-030: election order and declared transitions | 04 | Dependency |
| CR-031: terminal behavior | 04 | Dependency |
| CR-081: an elected root failure stands during cleanup, and branch and item failures stay local | 04 | Dependency |
| CR-082: queries and authority | 04 | Dependency |
| EV-050a: uncommitted `Delay` continuation stays retryable | 05 | Dependency |
| DU-084: failure evidence across ownership changes | 06 | Dependency |
| CP-002, CP-003, CP-033 and CP-034: joins, failure ownership and scope settlement | 08 | Dependency |
| MG-010: cancellation and termination commands | 09 | Dependency |
| MG-021: terminal event and state agree | 09 | Dependency |
| MG-064 and MG-083: lease release, loss and quarantine | 09 | Dependency |
| DR-036: backoff, quarantine and parking of continuations | 16 | Dependency |
| DR-038: lease occurrence and settlement | 16 | Dependency |
| `LeaseLostException` is terminal | 17 | Dependency |
| Status lists without transitions | 03, 04, 09 and 17 | Dependency on the status set, which does not change |
| AC-713 | 12 | Acceptance reference |
| AC-004 and AC-672: step failure, and deadlines against blocked failures | 12 | Acceptance reference for the dependencies |
| DR-AC-038: a missing expected ticket yields `LeaseLost` | 16 | Acceptance reference for the dependencies |

AC-713 has no tests yet. `RepositoryGuardTests` lists it as waived, as it does for AC-711. Task 4.1 removes the waiver. AC-713 therefore earns no coverage credit from this checkpoint.

## Provenance

- record rows: 392
- record bytes: 104,032
- record SHA-256: `619e08d0aad8ee3fe8a838f38a0de6b03113dacee1db11d1dcc1e173f89db309`
- synchronized operations: 308
- pending canonical operations: 5
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 308 |
| `SupersededByApprovedSuccessor` | 49 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 5 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 30 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 130
- record bytes: 10,622
- SHA-256: `5627abe3b3e68e5cf8335c85a911cd4a3aaad0befe468fe54aef55117e3c0d76`

| Capability | Pending | Synchronization task |
|---|---:|---|
| `durable-runtime` | 2 | plan-resource-aware-scheduling task 1.2 |
| `workflow-contracts` | 3 | add-managed-resource-integration task 1.2 |
