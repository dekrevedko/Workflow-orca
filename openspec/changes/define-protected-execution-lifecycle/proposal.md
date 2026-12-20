## Why

A clean retry can consume both pool tickets indefinitely simply because a different worker runs it ([#77](https://github.com/dekrevedko/Workflow-orca/issues/77)). A throwing condition can publish failure while a database lock still prevents release ([#139](https://github.com/dekrevedko/Workflow-orca/issues/139)). Both reproduce in one linear workflow. A parent awaiting a child also needs to know that the child's resource obligations have reached a valid disposition.

## What Changes

- Decide retry certainty from durable evidence. Require physical non-overlap for protected retries across takeover, preserve outstanding external jobs through successful step returns and distinguish a known rollback from a submission whose effect remains unknown.
- Use the lexical lease occurrence as the unit of settlement for every instruction, including an `If` with no step operation ID. Preserve the existing acquisition, control election, quarantine and confirmation rules.
- Require a verified release or a committed transfer to quarantine before making the protected outcome available to a parent, join, external reader or DAG. Keep a durable recovery action across separate workflow and governance commits.
- Verify intermediate states, worker changes, restart and stale evidence. Include the original typed failure [#128](https://github.com/dekrevedko/Workflow-orca/issues/128) as a control and distinguish the two valid parent schedules in [#138](https://github.com/dekrevedko/Workflow-orca/issues/138).

## Capabilities

### New Capabilities

None. These obligations extend the existing durable execution model.

### Modified Capabilities

- `durable-runtime`: classify handoff evidence and gate all protected exits and their consumers.
- `durable-persistence-and-outbox`: preserve fenced decisions and support exact reconciliation after interruption.
- `quality-and-verification`: require discriminating schedules and proof of worker-independent disposition.

## Impact

**Adopted contract amendment.** See the [synchronization record](artifacts/sync-openspec-provenance-2026-12-20.md). The maintainer accepted the direction on [35274855](https://github.com/dekrevedko/Workflow-orca/commit/35274855bf0b553741b33aa2cc7d9dfd2e19a0fe) subject to corrections. The reviewed packet includes the [design](design.md), [exact numbered amendments and authority inventory](artifacts/requirements-audit.md#proposed-numbered-amendments), three OpenSpec deltas and [verification plan](artifacts/verification.md). Runtime implementation follows independent review of adoption.

**BREAKING for Durable deployments on adoption.** Require a new provider protocol and a drained cutover. An ordinary returned failure supplies no proof that an integration did nothing. Only an engine proof or a deployment-trusted, versioned integration can establish a clean failure. Unclassified failures can retain capacity even on the original worker. The integration contract belongs to trusted Durable hosting. No new public builder or step-result variant is proposed.

An exact release and a committed quarantine permit different actions. Preserve all-terminal joins and independent siblings. Keep the cooperative scheduler, DAG bridge, existing provider tiers and process-local Ephemeral engine. No distributed transaction, elapsed-time release, exactly-once external guarantee or pre-RC endurance campaign.
