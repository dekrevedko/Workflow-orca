## ADDED Requirements

### Requirement: Durable worker registration freezes one complete operating policy
`OrcaCore.Hosting.DurableEngineHostOptions` in `OrcaCore.Durable.Hosting` SHALL expose a public get/init `DurableHostPolicyOptions OperatingPolicy` initialized to a new default instance. The new public sealed type in the same namespace and assembly SHALL expose the 18 public get/init properties, types, defaults and inclusive limits specified in document 17 section 17.4.

#### Scenario: Registration freezes a single set of options

- **WHEN** a host registers the Durable engine
- **THEN** `AddOrcaCoreDurableEngine` SHALL validate, own and freeze the full worker profile before any registration mutation. Existing options including `WorkflowEventFailureLimit` and the four separate grouping settings SHALL each have one declaration. The policy SHALL NOT introduce another public registration path, a binder, live mutation, or a new requirement on callback-only ingress.

#### Scenario: Omission and an equivalent explicit policy
- **WHEN** an otherwise identical worker is registered twice with omitted and explicit defaults
- **THEN** one worker graph SHALL use one immutable profile and preserve existing collection value equality
- **AND** caller mutation of source collections SHALL NOT change the running host

#### Scenario: Conflict or invalid member
- **WHEN** a profile contains a null policy, an out-of-range member, or a valid duplicate differs in any declared value including a masked limit or event failure limit
- **THEN** registration SHALL throw `ArgumentNullException` naming `OperatingPolicy`, `ArgumentOutOfRangeException` naming the invalid property, or `InvalidOperationException` for the conflict respectively
- **AND** the service collection and any accepted profile SHALL remain unchanged

#### Scenario: Only the validated values reach workers
- **WHEN** the host is built from the worker registration
- **THEN** the internal hosted options, pump arguments and runtime budgets SHALL derive from the frozen profile and any inconsistent projection SHALL fail startup before work
- **AND** XML documentation, an operator guide and a compiling public registration example SHALL document defaults, ranges, interactions, affected consumers, trade-offs, restart and rollback
