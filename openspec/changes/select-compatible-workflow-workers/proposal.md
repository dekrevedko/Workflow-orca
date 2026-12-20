## Why

A v1 worker can poison an accepted v2 start or publication even though another worker could process it. Extend the handoff guarantee behind #104 to every execution and dispatch path.

## What Changes

- Use `version-workflow-and-event-contracts` to select eligible work before claims and verify authority again before execution.
- Distinguish local absence and contention from invalid content, including callback-only ingress and recovery.
- **BREAKING** Require provider capability selection and durable pending diagnostics. Preserve controls and cleanup without workflow code.
- Validate equivalent local capabilities before starting Ephemeral work. Never introduce distributed ownership into Ephemeral.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `durable-runtime`: compatible activation and independent control.
- `durable-persistence-and-outbox`: eligible dispatch, fairness and failure accounting.
- `state-driven-runtime`: local readiness and single-owner revalidation.
- `event-routing-and-waits`: distinguish missing local code from invalid accepted work.

## Impact

Host registration, workflow scheduling, inbox, timer, outbox, expired-owner recovery, operations and provider claims. No worker directory, speculative conversion or broker dependency.

See the [independent design review](../support-typed-event-subscriptions/artifacts/design-review.md) for the decision, dependencies and remaining verification.
