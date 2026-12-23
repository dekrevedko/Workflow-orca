## Why

A step can compute for 20 seconds, use SQL for 100 milliseconds and then notify a customer for five seconds. Some integrations need a dynamically selected resource or a physical session that cannot be cleanly isolated as a workflow step.

## What Changes

- **Deferred option C.** Evaluate a managed operation boundary that uses the same resource identities, limits, accounting and recovery as [step admission](../add-shared-execution-resource-limits/proposal.md).
- Guard only the actual operation. Prevent duplicate acquisition through step and integration paths, aliases, nested calls and retries.
- Compare explicit step splitting with a managed adapter under load, cancellation and recovery. Require a separate adoption decision and evidence of a concrete advantage.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `workflow-contracts`: managed call lifetime, collision rules and retry semantics for a future integration boundary.

## Impact

Future application service adapters, dependency injection, admission infrastructure, telemetry and examples. No v1 surface, database driver dependency, public permit handle or implicit interception. V1 users can split compute, save and notify into separate steps.
