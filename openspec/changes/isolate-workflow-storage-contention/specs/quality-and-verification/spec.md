## ADDED Requirements

### Requirement: Storage qualification distinguishes independence from exclusion

Provider verification SHALL compare disjoint progress, same-key conflicts, retained history growth, scheduling pressure, recovery and cutover using reproducible workload definitions, controlled transaction barriers and actual supported storage. It SHALL publish failures by phase, observed bounds and variability, physical work and final integrity alongside timing. A development or reduced storage experiment SHALL NOT qualify another provider, scale envelope, conversion or release.

#### Scenario: Server contention is reproduced

- **WHEN** certifying PostgreSQL or experimental SQL Server
- **THEN** two independent sessions in one logical store exercise existing and absent keys, identical and conflicting starts, authority transfer, cancellation, timer expiry, locked and incompatible prefixes, independent progress, crash recovery and stale settlement under finite budgets

#### Scenario: Retention and traffic grow independently

- **WHEN** varying unrelated retained streams, active history depth, eligible backlog and same-key skew separately
- **THEN** evidence distinguishes admission, execution, output and settlement, records timeouts, waits, reads, writes, payload volume and latency distributions, and checks committed identities, order, final counts, attempts, wakes and outstanding obligations

#### Scenario: A server format is replaced

- **WHEN** validating SQL Server conversion with populated data
- **THEN** real-store tests cover clean activation, interruptions, damaged and unsupported sources, old-writer rejection, conflicting late evidence, restart before and after acceptance, missing DAG suffixes, changed projections, missing receipts, stale direct capabilities under clock rollback, typed maintenance inventory and independently verified preservation of protected and delivery obligations

#### Scenario: A local deployment is compared

- **WHEN** using an InMemory comparison or later qualifying an approved single-owner file provider
- **THEN** the comparison reports the actual ownership boundary, uses the same logical outcome assertions, and requires real-file owner exclusion, bounded queue progress and process-death recovery for any file-provider claim
