## ADDED Requirements

### Requirement: Protected execution tests distinguish placement from effect certainty

Verification SHALL vary worker placement independently of physical entry, return, external effect, scope shape and interruption point. Tests SHALL observe committed ordering and exact ticket conservation with deterministic controls. A terminal status, a final pool count or a timeout alone SHALL NOT constitute proof of ordering.

#### Scenario: Same business result with different external evidence

- **WHEN** one synthetic posting rolls back and another commits before losing its acknowledgement, each retried locally and after handoff
- **THEN** tests SHALL compare lease disposition for equivalent evidence across both workers, verify one business receipt and conserved balances, and reject release based only on a successful retry
- **AND** healthy work with verified cleanup SHALL drain without trusted stop intervention while unresolved work retains its units.

#### Scenario: Protected result visibility is probed under contention

- **WHEN** release is blocked, a competing owner resumes, or a crash separates intent, receipt and publication
- **THEN** tests SHALL inspect intermediate workflow and governance versions, authoritative ticket identities, admission slots and dependent outcomes
- **AND** controls SHALL fail on premature publication, valid work quarantined solely on migration, overlapping protected execution, late quarantine, partial receipt acceptance or double release.

#### Scenario: Recovery distinguishes the previous release from the next acquisition

- **WHEN** a detached child returns, a single-path sibling can progress and a parent attempts a fresh acquisition
- **THEN** tests SHALL distinguish ordinary continuation from dependent admission, prove no premature enqueue, cover both joins and reject rollover while obligations survive
- **AND** they SHALL verify takeover during blocked repair, confirmation before and after waiter registration, immediate FIFO transfer, conditional progress, old writer rejection and restored evidence.

#### Scenario: Different interruptions require different recovery evidence

- **WHEN** testing interrupted protected work
- **THEN** tests SHALL distinguish uninterrupted single entry from authorized non-overlapping retry of the same operation with one business receipt, and a completed step from an outstanding external job
- **AND** tests SHALL compare deadline races on local and root failures, one and multiple failures in reverse completion order under both joins, independent slot reuse after takeover and DAG node accounting
- **AND** tests SHALL cover competing confirmation IDs and tokens, loss before and after acceptance, automatic recovery after a pre-write outage, permanent contradictions and restores on either side of release with late old-store evidence.

#### Scenario: Identical failure signals need independent evidence

- **WHEN** a clean rejection and an uncertain submission have the same step result
- **THEN** verification SHALL include the unmodified predecessor inputs, the conservative unverified behavior and a production-equivalent trusted proof path
- **AND** it SHALL reject forged, substituted and partial attestations, and require ordinary release for proven clean work without stopping or confirming it manually.

#### Scenario: Ordinary qualification and endurance have distinct scope

- **WHEN** validating this change before release candidate qualification
- **THEN** verification SHALL use bounded model, integration, recovery and load cases
- **AND** twelve-hour endurance campaigns SHALL run only during release candidate qualification.
