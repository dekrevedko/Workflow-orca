<div align="center">

# 🐋 OrcaCore

**Typed workflows. Explicit durability. Your .NET host.**

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](global.json) [![Prerelease](https://img.shields.io/badge/release-0.1.0--preview.3-0078D4)](https://github.com/dekrevedko/Workflow-orca/releases/tag/v0.1.0-preview.3) [![Engine coverage gate](https://img.shields.io/badge/engine_coverage_gate-75%25-22863A)](docs/github-publishing-status.md) [![Apache 2.0](https://img.shields.io/badge/license-Apache_2.0-59636E)](LICENSE)

[Quick start](#use-in-another-project) · [Why OrcaCore](#why-orcacore) · [Comparison](#how-it-compares) · [Status](#current-status) · [Documentation](#documentation)

</div>

Build workflow logic in C#, keep execution inside your application, and choose the lifetime
your workload needs: **ephemeral** for process-local coordination, or **durable** with
PostgreSQL for the v1 production storage target or experimental SQL Server for persisted execution and recovery.

> **Available on NuGet.org:** [v0.1.0-preview.3](https://www.nuget.org/packages/OrcaCore.Engine.Ephemeral/0.1.0-preview.3)
> ships twelve installable packages. This is a pre-production preview; see [current status](#current-status)
> and [remaining work](#remaining-work) before adoption.

## Why OrcaCore

OrcaCore is built for teams who want workflow execution to be a deliberate part of their
.NET application architecture. Its strongest advantages are:

- **Two execution modes, shared application concepts.** Author typed definitions and work with
  definition/instance handles in both modes. Choose persistence explicitly; durable mode uses
  registered named steps, while ephemeral mode also supports lambdas.
- **State ownership you can reason about.** Each attempt receives detached state; winning
  attempts commit replacements. Parallel branches have isolated state and explicit joins and
  merges. This makes data flow visible in the workflow definition.
- **Results that preserve the decision.** Registration and start return inspectable typed
  outcomes. Start idempotency binds to the definition and input fingerprints, and terminal
  outputs are typed. Waiting for output supports cancellation of the caller's wait.
- **An engine that fits your host.** Register the engine role through dependency injection and
  choose its provider packages. Your application owns endpoints, authentication, and deployment;
  the engine runs in your .NET process.
- **Resource ownership beyond a timeout.** Durable resource scopes retain or quarantine capacity
  when external work remains ambiguous, so a timeout alone cannot make that capacity reusable.
- **The shipped packages are part of the validation.** Release CI restores the complete package
  set into a fresh external consumer and runs a typed workflow, in addition to engine and real
  PostgreSQL/SQL Server tests.

Read the [ephemeral guide](docs/ephemeral-engine-developer-guide.md) and
[delivery guarantees](docs/production-readiness.md#delivery-guarantees) for the precise boundaries.

```mermaid
flowchart LR
    App["Your .NET application"] --> API["Typed definitions & handles"]
    API --> E["Ephemeral engine<br/>Process-local execution"]
    API --> D["Durable engine<br/>Commits · checkpoints · recovery"]
    D --> PG[(PostgreSQL)]
    D --> SQL[(SQL Server)]
    D -. "development / testing" .-> Mem[(In-memory provider)]
    classDef application fill:#e8f0fe,stroke:#356ac3,color:#172b4d
    classDef engine fill:#e4f5ee,stroke:#23845b,color:#143b2b
    class App,API application
    class E,D engine
```

Choose one engine role per service container. The two modes share authoring concepts;
their persistence and supported step shapes remain explicit.

## A workflow in C#

This definition comes from the [runnable typed example](samples/OrcaCore.Examples/ExampleRunner.cs),
which includes host registration, idempotent start, and awaiting the typed output:

```csharp
var definition = Workflow.Ephemeral<CounterState>(
        DefinitionId.New(), DefinitionVersion.Initial)
    .Init<CounterInput>(input => new CounterState(input.Value))
    .Then(context =>
    {
        context.ReplaceState(context.State with { Value = context.State.Value + 1 });
        return ValueTask.CompletedTask;
    })
    .End(
        snapshot => new CounterOutput(snapshot.Value.Value),
        WorkflowOutcomeName.Create("completed"))
    .Build();
```

The sample starts with `41` and produces the typed result `42`.

## How it compares

OrcaCore's edge is the combination of embedded execution, explicit engine roles, and tightly
specified application contracts. The table describes where that combination is a good fit;
the alternatives also provide substantial capabilities of their own.

| Alternative | Its documented approach | Where OrcaCore fits better |
|---|---|---|
| [Workflow Core](https://github.com/danielgerlag/workflow-core#readme) | An embeddable .NET engine with fluent and JSON/YAML definitions, pluggable persistence, and concurrency providers. | You specifically want OrcaCore's typed start/output contracts, fingerprint-bound idempotency, detached attempt state, and explicit branch merges. |
| [Temporal](https://docs.temporal.io/temporal) | A durable execution platform comprising a Temporal Service and application workers. | You want the workflow engine embedded in your existing .NET host, with a process-local mode and a durable mode backed by your chosen SQL provider. |
| [Elsa Workflows](https://docs.elsaworkflows.io/) | .NET workflow libraries with C#, JSON, and visual authoring through Elsa Studio. | Your team keeps definitions in C# and prioritizes a focused typed API, explicit state ownership, and engine-role boundaries. |

Comparison reviewed **2026-10-16**, using the linked upstream documentation. These are
architecture and API tradeoffs. Comparative throughput, latency, and memory benchmarks have
not been published. OrcaCore is still a prerelease; features such as Saga, a visual workflow
designer, and broader lifecycle management are outside its current shipped surface.

## Current status

As of **2026-11-23**, **v0.1.0-preview.3** is the latest published package release for .NET 10.
It is a pre-production preview. APIs, provider schemas, and persistence formats can change.

**The next prerelease is qualified from source.** Since preview.3, the source on `master` has gained the public DAG run facade and fixes for
wait ownership, continuation leases, and child joins after restart. Durable resource pools now
recover from the latest committed state and grant eligible FIFO waiters when capacity increases.
Merged source `97dcd79e` passed all 34 DAG acceptance criteria, including both packed journeys.
[Readiness and deployment scope](docs/production-readiness.md) ·
[Hosted acceptance evidence](https://github.com/dekrevedko/Workflow-orca/actions/runs/47569770808)

### Published preview.3

| Item | Status |
|---|---|
| Distribution | Twelve packages on NuGet.org and authenticated GitHub Packages; package files and `SHA256SUMS` also available on the GitHub release |
| NuGet.org | [All twelve versions and source metadata verified; a fresh NuGet.org-only consumer returned `42`](https://github.com/dekrevedko/Workflow-orca/actions/runs/40997094707) |
| Published source | [`6b4ab95`](https://github.com/dekrevedko/Workflow-orca/commit/6b4ab952376de366a102e236b5e2b5b1ddfade41) |
| Release validation | [Build, tests, coverage, provider/integration tests, packaging and clean consumer passed](https://github.com/dekrevedko/Workflow-orca/actions/runs/40997094707) |
| Engine line coverage | Passed the approved **75%** gate |
| Downloaded packages | Exact twelve-package inventory, SHA-256 checksums and source metadata verified |
| Included changes | [#7: Retention](https://github.com/dekrevedko/Workflow-orca/pull/7), [#8: Shutdown](https://github.com/dekrevedko/Workflow-orca/pull/8), [#9: Native assessment](https://github.com/dekrevedko/Workflow-orca/pull/9), [#14: Native support](https://github.com/dekrevedko/Workflow-orca/pull/14) |

See the [preview.3 verification record](docs/releases/0.1.0-preview.3/published-2026-10-29.md) for registry checks, native results and the corrected native-gate incident.

## Use in another project

Install directly from NuGet.org in a .NET 10 project:

```powershell
dotnet add ./YourProject.csproj package OrcaCore.Engine.Ephemeral --version 0.1.0-preview.3
```

Replace `./YourProject.csproj` with your project path. For durable applications, reference
`OrcaCore.Durable.Hosting` and the PostgreSQL or SQL Server provider at the same version.
`OrcaCore.Providers.InMemory` is for development and testing. The
[package installation guide](docs/packages.md) covers the package roles and the alternative
GitHub release download feed.

## Remaining work

- Source builds include typed DAG execution and its local provider qualification. See the [release and deployment boundaries](docs/production-readiness.md).
- Released preview.2 retains issue #3's unsupported trimming/AOT profiles. Preview.3
  qualifies issue #13's bounded ephemeral recipe on the two tested x64 platforms.
  See [native support and startup requirements](docs/ephemeral-native-support.md).
- Retention is opt-in and is not a byte/RSS cap or a minimum result-retention guarantee.
  Shutdown requires the actual dependency owner to retain resources after `Incomplete`.

Issues [#1](https://github.com/dekrevedko/Workflow-orca/issues/1),
[#2](https://github.com/dekrevedko/Workflow-orca/issues/2) and
[#3](https://github.com/dekrevedko/Workflow-orca/issues/3) are closed. Preview 2 includes
the reviewed retention and cooperative shutdown APIs; see the
[release notes](docs/prerelease-notes.md) for behavior changes and limitations.

The durable continuation handoff test now waits for the second owner to claim the continuation
and checks for exactly one completed step after both owners finish. Both targets passed the full-bound
ephemeral wait-ownership checks for safety and conditional progress. [Handoff test](https://github.com/dekrevedko/Workflow-orca/pull/22) ·
[Wait-ownership qualification](verification/tla/wait-ownership/full-bound-results.md)

The shutdown API drains initialized pending starts and accepted handles through
an ordered Generic Host drainer, an explicitly owned host, or a plain-DI submission
gate. `ApplicationStopping` only closes admission; the engine's hosted stop or direct
`StopAsync` cancels and joins remaining work. Retain dependencies on `Incomplete`;
the [engine guide](docs/ephemeral-engine-developer-guide.md#shutdown-drain-recipes)
explains each ownership recipe and the `RunAsync` disposal caveat.

## Build and run from source

Use the SDK pinned by `global.json` and run from the repository root:

```powershell
dotnet build OrcaCore.slnx -c Release -warnaserror
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests/OrcaCore.Engine.Ephemeral.Tests.csproj
dotnet run --project samples/OrcaCore.Examples/OrcaCore.Examples.csproj
```

## Documentation

- [Ephemeral Engine Developer Guide](docs/ephemeral-engine-developer-guide.md)
- [Documentation Index](docs/README.md)
- [Active Implementation Index](docs/active-implementation-index.md)
- [Samples](samples/README.md)
- [Production Readiness Notes](docs/production-readiness.md)
- [Install packages and publish a prerelease](docs/packages.md)
- [Durable Driver Requirements](docs/specs/16-requirements-durable-driver.md)
- [Integration Gates](tests/OrcaCore.Integration.Tests/README.md)

The superseded prototype and its original solution metadata are preserved under
[`archive/legacy-poc/`](archive/legacy-poc/); the root `src/`, `tests/`, samples,
benchmarks, and solution are the active implementation.

## Native publishing assessment (approved 2026-10-21)

Issue #3's assessment is independently approved at 7639189 / verdict baae5ad.
The public-package consumer passes all sixteen JIT scenarios on Windows Server 2025
and Ubuntu 24.04. Trimmed and Native AOT defaults and JSON-reflection-enabled extras
are unsupported for the earlier preview.2 profile. That assessment grants no
native support to those released packages. See [the assessment harness](tools/ephemeral-native-assessment/README.md)
for the tested packages, toolchain, raw evidence and reproduction instructions.

## Native AOT and trimming (issue #13; published in preview.3)

User-approved corrected source `d8c55f3`, with review-only child `25fa36c`, passes the selected
public ephemeral recipe on Windows Server 2025 x64 and Ubuntu 24.04 x64 in JIT,
full-trim and Native AOT profiles. [Native run 40762764617](https://github.com/dekrevedko/Workflow-orca/actions/runs/40762764617)
records source qualification in six cells, 384 cases total. Preview.3 is now published;
[exact-asset run 40998543857](https://github.com/dekrevedko/Workflow-orca/actions/runs/40998543857)
passed 384/384 cases against the released package files. Preview.2 lacks
`WorkflowJsonMetadata` and retains its earlier unsupported assessment. No broad
compatibility badge is granted.

The [qualified recipe](docs/ephemeral-native-support.md) explains packages,
source-generated metadata, process-wide startup order, the finite type boundary
and diagnostics. Keep product converter attributes; do not add the public factory
to context options. Live event delivery/resumption and outgoing publishing remain
outside native credit. Durable/DAG/providers and other RIDs need separate proof.

## Issue #16 checkpointed source

The Task 3 checkpoint adds `WorkflowFailure.ExceptionType`, original business
exceptions in `WorkflowOutputUnavailableException.InnerException`, and passive
`WaitForSettlementAsync` on issued ephemeral handles. The
[resource-owner recipe](docs/ephemeral-engine-developer-guide.md#issue-16-resource-release-recipe)
explains when per-instance settlement allows resource disposal and when a
host-wide join is required.

The selected ephemeral recipe passed 392 cases across Windows Server 2025 and
Ubuntu 24.04 x64 in JIT, full trimming and Native AOT. The run used a matched
`0.0.0-phase0` feed for source qualification. Published `0.1.0-preview.3`
predates these APIs. Use a future matched package version for rollout and
qualify its exact release assets separately. [Native run 42554435708](https://github.com/dekrevedko/Workflow-orca/actions/runs/42554435708)
