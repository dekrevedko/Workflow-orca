# Parallel master integration and unapproved D01 proposal inventory

Master ed1caad9 (PR #50) changes SQL Server support wording and package validation, with no executable durable metadata change. Both E06 and incoming SQL provenance remain immutable in the 57-artifact predecessor catalog. Whole-document replay of SQL edits on the E06 parent and E06 edits on the SQL parent commutes for documents 12 and 17; exact parent projections remain checked.

This structural ownership inventory includes four explicitly unapproved D01 requirements outside canonical. G1/G2 review and canonical synchronization remain pending. The historical field semanticApprovalEligible means only zero pending operations against existing canonical requirements; it does not grant approval to an outside capability, source implementation, owner merge, external review or hosted qualification.

Integration-only (excluding the four proposed D01 rows): 258 rows, 69,359 bytes, SHA-256 c8f5de0465ca3934bb7ba980aaa30e189debd53898777a440ceb536874449aac. The actual proposal-stage inventory follows.

- record rows: 262
- record bytes: 70,237
- record SHA-256: `a703f94ec82f40923b6a662b7bfc04eec08cfdac5075dbb47a10f3ff67323f7c`
- synchronized operations: 211
- pending canonical operations: 0
- declared new-capability requirements outside the canonical set: 7
- semantic approval eligible: yes

| State | Count |
|---|---:|
| `Synchronized` | 211 |
| `SupersededByApprovedSuccessor` | 44 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 0 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 7 |

- canonical capability directories: 16
- record bytes: 646
- SHA-256: `ee93ac139973a906e62aa7957e7ee36fa79e03ab8d0ff3710e405896d2ed42e0`
- capability directories: 63
- record bytes: 5,075
- SHA-256: `2d2c9857721831feb69d4755cddd95ef9d975ac2917b70ebfd6d429749f75cbd`

Fresh native guard, strict OpenSpec and release-package evidence and Astra integration review are required separately from this computed candidate.
