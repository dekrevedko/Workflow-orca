## Why

A clean retry can consume both pool tickets indefinitely simply because a different worker runs it ([#77](https://github.com/dekrevedko/Workflow-orca/issues/77)). A throwing condition can publish failure while a database lock still prevents release ([#139](https://github.com/dekrevedko/Workflow-orca/issues/139)). Both reproduce in one linear workflow. A parent awaiting a child also needs to know that the child's resource obligations have reached a valid disposition.

## What Changes

- Decide retry certainty from durable evidence. Preserve valid physical exclusion across takeover and distinguish a known rollback from a submission whose effect remains unknown.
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

**Design review only.** Baseline [35274855](https://github.com/dekrevedko/Workflow-orca/commit/35274855bf0b553741b33aa2cc7d9dfd2e19a0fe). Read [the decisions](design.md), [requirements audit](artifacts/requirements-audit.md) and [verification plan](artifacts/verification.md). No canonical amendments, product code, public types, schema, deployment or release changes are authorized by this proposal. The design may require versioned storage and an explicit integration contract. Both remain review decisions.

Keep the existing cooperative fiber scheduler, DAG child protocol, provider support tiers and independent ephemeral engine. No additional scheduler, nested fan-out, distributed transaction, automatic release on expiry, or promise of exactly-once external effects. Twelve-hour endurance belongs exclusively to release candidate qualification.
