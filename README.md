<div align="center">

# 🐋 OrcaCore

**Typed workflows. Explicit durability. Your .NET host.**

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](global.json) [![Prerelease](https://img.shields.io/badge/release-1.0.0--rc.1-0078D4)](https://github.com/dekrevedko/Workflow-orca/releases/tag/v1.0.0-rc.1) [![Engine coverage gate](https://img.shields.io/badge/engine_coverage_gate-75%25-22863A)](docs/github-publishing-status.md) [![Apache 2.0](https://img.shields.io/badge/license-Apache_2.0-59636E)](LICENSE)

[Quick start](#use-in-another-project) · [Why OrcaCore](#why-orcacore) · [Comparison](#how-it-compares) · [Status](#current-status) · [Documentation](#documentation)

</div>

> [!NOTE]
> **Current source is pre-RC.** [Build this checkout](#build-and-run-from-source) to evaluate the refactored runtime.
>
> [RC1 verification history](#road-to-rc1) · [Developer guide](docs/developers/README.md) · [Runnable examples](docs/developers/examples.md) · [GitHub wiki](https://github.com/dekrevedko/Workflow-orca/wiki) · [Offline wiki](docs/wiki/Home.md)

Build workflow logic in C#, keep execution inside your application, and choose the lifetime
your workload needs: **ephemeral** for process-local coordination, or **durable** with
PostgreSQL for the v1 production storage target or experimental SQL Server for persisted execution and recovery.

> **Published prerelease** [v1.0.0-rc.1](https://www.nuget.org/packages/OrcaCore.Engine.Ephemeral/1.0.0-rc.1)
> contains twelve packages built from an earlier revision. See the [release status](#current-status) and
> [readiness guide](docs/production-readiness.md) before adoption.

## A workflow in C#

**When customs clears a container, release it to the warehouse.** The port can send its
clearance before the carrier imports the manifest. Both use the container number, so
the workflow can match the two messages in either order.

```csharp
var cleared = WorkflowEventContract.Create(
    EventName.Create("customs-cleared"), EventContractVersion.Initial);

var release = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
    .Init<string>(container => container)
    .Wait(cleared, shipment => CorrelationId.Create(shipment.Value))
    .End(shipment => $"release {shipment.Value}")
    .Build();
```

Run the [complete example](samples/OrcaCore.Examples/RealWorld/customs/README.md) from
the repository root with .NET 10. It uses the durable engine with process-local storage.

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world customs
```

**Output**  `customs => release box-38`

| What would you like to build? | Start with |
| --- | --- |
| Calculate an order total in memory | [Checkout](samples/OrcaCore.Examples/RealWorld/checkout/README.md) |
| Wait for a signed delivery | [Proof of delivery](samples/OrcaCore.Examples/RealWorld/delivery-proof/README.md) |
| Check stock and payment before shipping | [Fulfillment DAG](samples/OrcaCore.Examples/RealWorld/fulfillment/README.md) |
| Book a cancelled appointment in PostgreSQL | [Clinic waitlist](samples/OrcaCore.Examples/PostgreSql/clinic-slot7/README.md) |

[Browse all 36 business examples](docs/developers/real-world.md) · [Choose an engine](docs/developers/examples.md)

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

## Road to RC1

This section records the verification work behind the published RC1 packages.
The refactored source requires its own release qualification.

What happens if a timer fires just as an event arrives, or a worker retries a write
after losing its lease? We check these races in models, in the engines and against
real databases. The [verification roadmap](docs/implementation/tla-coverage-progress-2026-12-06.md)
covers **36 completed cases** across ephemeral execution, durable messaging, resource
governance and DAGs, including inventory and review.

| Check | What we ask | Evidence |
| :--- | :--- | :--- |
| 🧪 **FsCheck** | Can a generated sequence of claims, retries or rollbacks break ownership? | [6,200 in-memory cases across two seeds](verification/engines/README.md) with smaller reproductions on failure |
| 🔀 **Coyote** | Who wins when a timeout races an event or shutdown races a continuation? | 525 controlled paths across [ephemeral races](verification/engines/CoyoteProbe/README.md) and [durable claims](verification/engines/AppendProperties/README.md) plus native shutdown checks |
| 🔭 **TLA+** | Can a finite protocol model lose a wake or grant capacity twice? | [26 focused TLC profiles](verification/engines/Invoke-ProtocolChecks.ps1) with nine completed searches and 17 expected counterexamples |
| 📐 **Lean** | Which DAG decisions follow from the model's assumptions? | [Proofs mapped to C#](verification/lean/TRACEABILITY.md) and [production history comparisons](verification/lean/PRODUCTION.md) for scheduling, joins and replay |

**Would the tests catch a regression?** The [mutation run](verification/engines/check_mutations.py)
detected all 13 selected faults injected into disposable copies of the engine and provider
sources. The [coverage map](verification/engines/Coverage.md) explains the bounds of each
check. For example, native tests cover lane turnover during shutdown because Coyote
cannot fully control that cancellation path.

**RC1 qualification** · [Review the supported configurations](docs/v1-acceptance-checklist.md)
and [package evidence](docs/releases/1.0.0-rc.1/README.md). PostgreSQL 17 is the durable
target. SQL Server remains experimental. Each deployment needs its own access and alert checks.

**SQL Server users building from source** should review the [offline conversion guide](openspec/changes/isolate-workflow-storage-contention/artifacts/cutover.md)
before replacing a worker. The new workflow storage format requires a fresh target.
Keep older writers isolated and preserve a verified backup.

[Run the checks](verification/engines/README.md) · [Build a durable worker](docs/developers/durable.md) · [Track release readiness](docs/v1-acceptance-checklist.md)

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

**Current checkout.** The refactored .NET 10 runtime is pre-RC. Use the
[source build](#build-and-run-from-source) for this candidate. Release qualification,
including the 12-hour endurance run, remains pending. [Stable 1.0 plans](docs/release-1.0.0-draft.md)

**Published packages.** [v1.0.0-rc.1](https://github.com/dekrevedko/Workflow-orca/releases/tag/v1.0.0-rc.1)
addressed a durable wait race and reduced PostgreSQL governance storage overhead.
For that release, start with a fresh schema and follow the
[cutover and rollback guide](docs/migration-to-1.0.md). The results below apply to
the published package hashes.

| Qualification | Result |
|---|---|
| Release source | [`2445b284`](https://github.com/dekrevedko/Workflow-orca/commit/2445b2847fb98e89d832fc1c7d14eeeaada6b870) · [Twelve package hashes](docs/releases/1.0.0-rc.1/optimized/SHA256SUMS) |
| [CI and native tests](https://github.com/dekrevedko/Workflow-orca/actions/runs/49220946989) | Both packaged journeys, all 34 acceptance criteria and 392 ephemeral native cases passed |
| [PostgreSQL 17](docs/releases/1.0.0-rc.1/operations.md#optimized-rc1-qualification) | 312 sustained windows and 20 worker-loss trials passed on the reference setup |
| Registry consumers | [NuGet.org](https://github.com/dekrevedko/Workflow-orca/actions/runs/49466710976/job/152277070587) and [GitHub Packages](https://github.com/dekrevedko/Workflow-orca/actions/runs/49466796745/job/152284276776) each restored all twelve packages and returned `42` |

[RC1 evidence and limits](docs/releases/1.0.0-rc.1/README.md) ·
[Readiness and deployment scope](docs/production-readiness.md)

## Use in another project

To evaluate the published RC1 packages in a .NET 10 project, install from NuGet.org.

```powershell
dotnet add ./YourProject.csproj package OrcaCore.Engine.Ephemeral --version 1.0.0-rc.1
```

Replace `./YourProject.csproj` with your project path. For durable applications, reference
`OrcaCore.Durable.Hosting` and the PostgreSQL or SQL Server provider at the same version.
`OrcaCore.Providers.InMemory` is for development and testing. The
[package installation guide](docs/packages.md) covers the package roles and the alternative
GitHub release download feed.

## Remaining work

- EKS identity and deployment have a separate qualification scope. SQL Server
  remains experimental. See the [provider and deployment boundaries](docs/production-readiness.md).
- Native AOT and full trimming are qualified for the bounded ephemeral recipe
  on Windows Server 2025 and Ubuntu 24.04 x64. See [startup requirements](docs/ephemeral-native-support.md).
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
- [24 console workflows and 12 PostgreSQL jobs](docs/developers/real-world.md)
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

## Native AOT and trimming

Preview.4 passed 392 cases on the exact release packages in JIT, full trimming,
and Native AOT. The issue #13 preview.3 qualification ran 384 cases on its
release packages. [Preview.4 qualification](docs/releases/0.1.0-preview.4/published-2026-12-05.md#native-qualification) ·
[Preview.3 qualification](docs/releases/0.1.0-preview.3/published-2026-10-29.md)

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

RC1 includes these APIs. The selected ephemeral recipe passed 392 cases
across Windows Server 2025 and Ubuntu 24.04 x64 in JIT, full trimming and Native
AOT on the exact release packages. [Release qualification](docs/releases/1.0.0-rc.1/README.md#optimized-rc1)
