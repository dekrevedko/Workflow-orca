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

#### Scenario: Ordinary qualification and endurance have distinct scope

- **WHEN** validating this change before release candidate qualification
- **THEN** verification SHALL use bounded model, integration, recovery and load cases
- **AND** twelve-hour endurance campaigns SHALL run only during release candidate qualification.
