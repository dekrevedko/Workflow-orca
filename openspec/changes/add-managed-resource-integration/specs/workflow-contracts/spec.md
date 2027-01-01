## ADDED Requirements

### Requirement: Managed integration binds one resource per physical operation
If this future capability is adopted, a managed adapter SHALL resolve a canonical operation resource before obtaining a permit. It SHALL share the existing catalog, scope, ceilings, rolling history and diagnostics with step admission. It SHALL govern the physical operation through return or permitted distributed reclamation and SHALL expose no raw permit or provider transaction to workflow authors.

#### Scenario: Mixed long-running step
- **WHEN** a step computes, performs one managed save and sends a notification
- **THEN** only the save occupies database capacity, and only an authorized call spends a start

#### Scenario: Dynamic resource and session mapping
- **WHEN** an adapter chooses a tenant at runtime or a physical session is replaced
- **THEN** it resolves a validated key, refuses missing or ambiguous bindings before I/O and claims per-session rates only with demonstrable stable session identity

### Requirement: Managed integration prevents nested capacity acquisition
The runtime SHALL reject a managed operation in a step already subject to ordinary admission, a live protected scope or an outstanding managed operation. Statically known combinations SHALL fail preflight. Hidden or indirect combinations SHALL fail before any additional wait, charge or side effect.

#### Scenario: Alias reaches the same single slot
- **WHEN** an injected service attempts to acquire the caller's resource through a different alias after an asynchronous hop
- **THEN** the call fails with a collision diagnostic without waiting behind itself, leaking the outer grant or spending a second start

#### Scenario: Sequential and nested calls
- **WHEN** a step makes two calls in sequence and then an adapter attempts a nested call
- **THEN** each completed sequential call has a distinct identity and the nested acquisition fails before admission even on a different key

### Requirement: Managed retries disclose their replay boundary
The adapter SHALL distinguish an operation's idempotency key from physical invocation identity and preserve cancellation and timeout fences. A lost stack SHALL recover only at an explicit durable boundary. The integration SHALL document retained worker capacity, possible replay before the call and downstream responsibility for effect deduplication.

#### Scenario: Lost save acknowledgement
- **WHEN** SQL commits and the workflow process exits before receiving the reply
- **THEN** the documented step recovery path is followed, new physical calls consume starts and the sample independently checks one idempotent receipt

#### Scenario: Cancellation during acquisition or execution
- **WHEN** cancellation wins before entry or a running operation ignores cancellation
- **THEN** an unadmitted call leaves no debit and a started call retains its grant under the shared physical-lifetime rules
