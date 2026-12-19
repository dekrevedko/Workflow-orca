# Pending instance ownership requirements

The candidate retains all 297 records from PR #74 at `4224315b`. Removing the 15 rows for `serialize-workflow-instance-execution` reproduces the prior 78,291 bytes and SHA-256 `227ec1562df2297dd8792074d6babae2644c220160fbba75be33e36770883f37`. The prior 77 capability paths and 17 canonical directories are unchanged. The five new paths belong to this proposal. All new operations remain pending independent contract review and synchronization. No runtime change is authorized.

- record rows: 312
- record bytes: 81,596
- record SHA-256: `d09a02c240e97353e2382d7c6f5a4b2e03aa850c1d3f138030a80b7fd78f1bf0`
- synchronized operations: 219
- pending canonical operations: 15
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 219 |
| `SupersededByApprovedSuccessor` | 48 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 13 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 2 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 30 |

| Capability | Pending | Synchronization task |
|---|---:|---|
| `durable-persistence-and-outbox` | 4 | serialize-workflow-instance-execution task 1.4 |
| `durable-runtime` | 5 | serialize-workflow-instance-execution task 1.4 |
| `management-and-querying` | 2 | serialize-workflow-instance-execution task 1.4 |
| `quality-and-verification` | 1 | serialize-workflow-instance-execution task 1.4 |
| `state-driven-runtime` | 3 | serialize-workflow-instance-execution task 1.4 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 82
- record bytes: 6,665
- SHA-256: `ea26847fba65eacb8e68a1b20678941cb667424e8ca15a49a51d8f073387700e`
