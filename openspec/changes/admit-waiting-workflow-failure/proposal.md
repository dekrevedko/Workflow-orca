# Let a waiting workflow fail

## Why

A workflow can fail while its status is `Waiting`, and both engines already do this. The [declared transition table](../../../src/OrcaCore.Core/Lifecycle/LifecycleMachine.cs) has no such rule. If Ephemeral failures were routed through the current table, some failed workflows would stay `Waiting` forever. The [Ephemeral inventory](../centralize-internal-lifecycle-transitions/artifacts/ephemeral-writers/inventory.md#1-a-waiting-instance-can-fail-but-the-table-has-no-such-rule) reproduced that.

The [lifecycle change](../centralize-internal-lifecycle-transitions/proposal.md) may not add a transition itself. Its [contract](../centralize-internal-lifecycle-transitions/artifacts/contracts.md#retained-requirements) allows no new legal business edge. This change supplies the missing rule for separate approval.

## What Changes

- Add one rule to the Core table: `Waiting` with `Fail` leads to `Failed`. The table grows from 16 to 17 rules.
- Limit it to failures that already end the whole instance. Existing rules still decide which ones do, and a step that fails in a branch or item still waits for its join.
- State who may use it. The failure must first win the existing election. A due workflow deadline, a termination or an accepted cancellation that was elected earlier still wins.
- Keep `CancellationRequested`, `Pending` and every terminal status without a `Fail` rule.
- Require that an elected failure is never discarded in a way that leaves the workflow `Waiting`.
- Leave every rule that retries, quarantines or keeps a fault for a join as it is.
- Require the same status, authored location and occurrence when the same step failure ends the workflow in both engines. Keep the code and message that each engine already reports.

Visible behavior should not change. Both engines already fail waiting workflows. Every step failure that was compared had the same status, location and occurrence in both. Codes and messages usually matched too, but not always. The [evidence](artifacts/evidence.md#other-failures-differ-between-the-engines) lists those differences. This change does not resolve them or depend on them.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `state-driven-runtime`: Add the conditions under which a waiting workflow fails.

## Impact

Adds one declaration in Core, one cell in its test matrix, and behavior tests in both engines. The [contract packet](artifacts/contracts.md) proposes one numbered requirement and one acceptance criterion. Public API, persisted events, schema and the number of store operations stay the same.

Routing the Ephemeral `Fail` call through the table remains [lifecycle task 2.4](../centralize-internal-lifecycle-transitions/tasks.md). Durable alignment remains lifecycle task 2.5, which waits for [PR 161](https://github.com/dekrevedko/Workflow-orca/pull/161).

These related findings are out of scope:

| Finding | Where it belongs |
|---|---|
| The public status says `Waiting` while a resumed step runs | A separate bug fix, because it changes visible behavior |
| A wait registered while the instance is already `Waiting` | Lifecycle task 2.4 preserves it |
| A rollback can overwrite a terminal status | Lifecycle task 2.4 guards all three rollback paths |
| The engines treat some failed conditions, selectors and branch states differently | A separate decision. This change preserves both behaviors. |
