# Centralize internal lifecycle transitions

## Why

[Core already declares workflow transitions](../../../src/OrcaCore.Core/Lifecycle/LifecycleMachine.cs). Eligibility checks, status assignment, protected lease reconciliation and outbox settlement are distributed across different call sites. A caller can validate one action and independently choose its outcome. The [confirmation repair policy](../../../src/OrcaCore.Engine.Durable/Driver/LeaseConfirmationTransitions.cs) demonstrates a smaller way to ask whether an edge is legal and obtain its result together.

## What Changes

- Before production implementation, compare [Stateless](https://github.com/dotnet-state-machine/stateless) directly, Stateless with a thin adapter, and a small internal immutable evaluator. Use the current OrcaCore paths as the control. The [comparison plan](design.md#compare-three-implementations-before-migration) defines the evidence and selection rules.
- Share generic transition mechanics across lifecycles while keeping each instance's state and execution authority in its existing owner. Require one rule source per lifecycle regardless of which approach wins.
- Let each lifecycle define its states, triggers, facts and reasons. Derive `CanTransition` from `Decide`. A decision distinguishes a permitted change, an already satisfied request, a rejection and a need for fresh evidence. Reject ambiguous matches without relying on declaration order.
- Reuse Core for common workflow decisions in Ephemeral and Durable. Keep aggregate fiber status, cancellation acknowledgement, terminal cleanup and persisted replay distinct.
- Reuse the evaluator for protected lease reconciliation and in-process outbox decisions. Keep database authority predicates atomic. Verify equivalent decisions on InMemory, PostgreSQL and SQL Server.
- Inspect the declared rules for omissions and conflicts. Test forbidden transitions, stale evidence and restart behavior. Compare existing and proposed decisions before migrating each caller. Preserve current externally visible outcomes.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `state-driven-runtime`: Make the internal transition decision and its authority boundary explicit.
- `quality-and-verification`: Require independent transition matrices and executable checks for the migrated paths.

## Impact

Targets Core, both engines, existing provider rules and certification tests. The [contract packet](artifacts/contracts.md) proposes two additive requirements. Stateless is an experimental dependency in isolated builds only. Production adoption requires a reviewed selection and package impact assessment. Preserve the existing public API, persisted state, schema, host options and database operation count. DAG progression retains its existing reducer. This change can proceed independently of the persistence optimization experiments.
