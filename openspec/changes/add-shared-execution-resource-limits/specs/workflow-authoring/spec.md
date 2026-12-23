## ADDED Requirements

### Requirement: Named steps declare one ordinary execution resource
The compiler SHALL accept a resource declaration on the immediately preceding named step or a default on its exact step type in either engine. It SHALL normalize both into one requirement with an ordinal name and optional class, fingerprint the normalized requirement, and preserve unbound definition identities. No implicit inference from base types, lambdas, services or host registration is permitted.

#### Scenario: Two declarations resolve to one admission
- **WHEN** a workflow repeats the same key and class supplied by the exact step default
- **THEN** it compiles to the same fingerprint and single request as either spelling alone
- **AND** another step sharing the key competes for the same configured capacity without host enumeration of step types

#### Scenario: Ambiguous or unsafe composition
- **WHEN** the decorator is repeated, misplaced, conflicts with a default, decorates a lambda, stacks with a transient pool or appears inside a live protected scope including through a default
- **THEN** authoring or compilation rejects the combination with the offending location before execution

#### Scenario: Changing the operation
- **WHEN** a new definition changes the resource or class on one occurrence of a repeated step
- **THEN** only that occurrence changes its requirement and the structural fingerprint changes
- **AND** changing operational ceilings alone leaves the fingerprint unchanged

#### Scenario: Explicit named step under trimming
- **WHEN** a definition explicitly registers a named step with an exact-type resource attribute under supported Ephemeral Native AOT
- **THEN** its descriptor matches the fluent declaration without assembly scanning or inherited attributes. An unrelated definition retains its prior fingerprint and needs no resource catalog
