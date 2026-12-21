# Parameter and constant audit

The [engine and hosting inventory](engine-inventory.md) follows all 18 properties of [DurableHostedServiceOptions](../../../../src/OrcaCore.Durable.Hosting/DurableHostedServiceOptions.cs) from declaration to use. The [provider and adjacent runtime inventory](providers-inventory.md) covers all three provider implementations, shared abstractions, DAG, Ephemeral, SQL and deployment details. Both reviewed the same production source tree as `b3e98dbd`. The intervening PostgreSQL change only touched a test.

## Method and limits

A syntax scan of all 474 tracked C# files under `src/` used Roslyn with `NET10_0`, `NET` and `NET10_0_OR_GREATER` defined. It enumerated 2,253 numeric literals, 329 constant field declarations, 13 local constant declarations, 112 static readonly fields, 649 parameter defaults, 267 property initializers and 89 invocations containing `TimeSpan.From`. Categories overlap. For example a one-second initializer contributes to three categories. These are source occurrences, not a count of tunable settings.

Two source reviews traced the operational candidates, including SQL and constants hidden behind helper methods. The appendices group findings by responsibility. This method does not prove the absence of derived values, inactive conditional branches or constants embedded in every string. Test fixtures, samples, tooling, benchmarks and historical prototypes do not define runtime defaults.

## Decisions for this change

| Disposition | Source of truth and scope |
|---|---|
| Expose 17 existing hosted settings | Use the [operator table](configuration.md) for names, defaults, ranges and consumers. Include the two segment and two retry values that current worker registration drops. |
| Expose one literal | Give the expired-owner scan tick its own property. Five seconds is the default and ceiling. Preserve the separate control acknowledgement limit. |
| Delegate one existing setting | Worker concurrency belongs to the [grouping change](../../bound-durable-continuation-grouping/artifacts/configuration.md) with K, E and B. No second worker limit. |
| Retain existing public controls | Structured path and throttle limits, pool partition and review, workflow-event failure limit, author-level timeouts and retries, DAG node limits, Ephemeral retention, explicit queries and provider connection settings retain their current owners. Compare the entire worker profile. |
| Consolidate worker defaults | Use engine-owned definitions for segment and continuation policy defaults consumed by engine and host. Use a hosting-owned source for intervals, batches, lease values, diagnostics, drain and validation. Project once to internal services. Test default construction and registration against the same table. |
| Name internal bounds | Give the four-second drain allowance, shared command and time bounds, exponential cap, maximal timer delay and expired-owner ceiling explicit owners. Preserve the smaller shared-turn limit, follow-up, dispatch, retry and wake bounds. Keep the registered clock consistent for hosted local scheduling and inbox retry checks. |
| Consolidate by meaning only | Keep one direct-call lease fallback across providers within current assembly access. Keep hosted claim defaults independent by lane. Keep the old JSON fallback fixed. Share safe delay arithmetic where schedules agree, independently of policy inputs. Never feed continuation settings into inbox or event delivery. |
| Preserve protocol and deployment policy | Ownership windows, proof and settlement, lock budgets, repair page sizes, retention, SQL migration, compiler identities, payload formats, quotas and DAG turn rules are outside this API. The appendices' suggestions for naming or further tuning in these areas are follow-up candidates only. |

## Findings at the proposal baseline

- [Worker registration](../../../../src/OrcaCore.Durable.Hosting/OrcaCoreDurableEngineServiceCollectionExtensions.cs) supplies `DurableDriverBudget.Default` and omits both continuation retry arguments. Wiring only the internal options object would leave four properties ineffective. The same file's `SameProfile` omits the already public event failure limit.
- [DR-051 and DR-OQ-3](../../../../docs/specs/16-requirements-durable-driver.md) and [the matrix](../../../../docs/specs/17-selected-mode-capability-matrix.md) disagree on availability and defaults. Preserve the [shipped driver](../../../../src/OrcaCore.Engine.Durable/Driver/DurableDriverModels.cs) values with distinct shared-turn and ownership ceilings.
- The [retired test](../../../../tests/OrcaCore.Hosting.Tests/DurableDriverTelemetryAndOptionsTests.cs) uses a removed registration method. Port the behavioral assertions to the supported worker graph. A passing internal options getter is insufficient evidence.
- [#126](https://github.com/dekrevedko/Workflow-orca/issues/126) remains open for implementation evidence. Shorter leases can reduce the recovery wait after loss. They cannot fix eligibility, ordering, missing evidence or unsafe settlement defects by themselves.

## Implementation check

At `9f06dbd4` the same Roslyn scan covered 480 production C# files. It found 2,278 numeric literals, 333 constant fields, 13 local constants, 111 static readonly fields, 657 parameter defaults, 275 property initializers and 85 calls containing `TimeSpan.From`. The counts include overlap and the shipped policy declarations. The [initial scope](engine-inventory.md) and [provider inventory](providers-inventory.md) describe the pre-change code.

- The [worker policy](../../../../src/OrcaCore.Durable.Hosting/DurableWorkerPolicy.cs) supplies the hosted intervals, batches, leases, inactivity and drain values. The earlier five-second literal is now an independently validated scan interval. Four seconds of cleanup and the five-second scan ceiling remain safety limits.
- [Registration](../../../../src/OrcaCore.Durable.Hosting/OrcaCoreDurableEngineServiceCollectionExtensions.cs) now passes both segment settings and both retry settings to the engine. The [public profile](../../../../src/OrcaCore.Durable.Hosting/DurableEngineHostOptions.cs) also retains the event limit and all four continuation limits. Conflicting duplicates fail before they change registrations.
- The [registration tests](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface/DurableHostPolicyRegistrationTests.cs) cover accepted ranges and defaults. The [hosted tests](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface/HostedPolicyTests.cs) check that workers consume the settings.
- Independent meanings stay separate. Inbox failure, delivery generation, workflow retry and continuation quarantine keep separate counters. A shared saturating calculation does not couple their settings. The three follow-ups, two dispatch opportunities, one immediate retry and 32-command, one-second shared ceilings remain fairness limits. Direct claim fallback, serialized compatibility fields and provider locks retain their original semantics.
