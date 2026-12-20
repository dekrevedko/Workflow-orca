# Typed subscription authoring and projection

The following development checks used .NET SDK 10.0.403 on Windows x64 in the implementation worktree based on `61d669a4`.

## Compiler and contract tests

The 36 Release cases in `SubscriptionContractTests`, `WorkflowContractManifestTests` and `EventEnvelopeContractTests` passed without skips. These include 20 new cases covering both modes, root and nested scope placement, unmodified descriptor calls, member overlap, nominal lookalikes, selector detachment, reversed declaration order, snapshot copying and timeout identity. The generated reader probe loads a new metadata registry, verifies the manifest against reflection and checks that an omitted member fails with `SFE-TYPE-003`.

In the full Release Core run 453 tests passed and one repository-wide criterion check failed. The first missing trait was AC-665 for the subsequent dead-letter change. That check remains enabled. The subscription tests do not claim coverage of the later operator contract.

```powershell
dotnet test tests/OrcaCore.Core.Tests -c Release --filter 'FullyQualifiedName~SubscriptionContractTests|FullyQualifiedName~WorkflowContractManifestTests|FullyQualifiedName~EventEnvelopeContractTests'
dotnet build src/OrcaCore.Engine.Ephemeral -c Release
./openspec/changes/support-typed-event-subscriptions/artifacts/qualify-subscription-consumer.ps1
```

## Consumer and native tests

The [consumer runner](qualify-subscription-consumer.ps1) uses the installed .NET 10 SDK, Windows x64 Native AOT toolchain and cached packages. The [public compile fixture](../../../../tests/OrcaCore.Core.Tests/Compilation/SubscriptionConsumer.cs.txt) compiled against OrcaCore.dll alone with warnings as errors. Defining `NEGATIVE` rejected all ten deliberately invalid calls and casts. These cover payloadless and unrelated members, unsafe casts, narrowing a family result, using a shared declaration for a dynamic wait, misplaced Subscribe and an occurrence-level filter.

The [generated reader probe](../../../../tests/OrcaCore.Core.Tests/Compilation/SubscriptionNativeConsumer.cs.txt) disables reflection serialization. Each variant rejected a missing generated reader and verified two family snapshots and clean shutdown.

| Variant | Dynamic code supported | Parked | Concrete and family projection | Following step had no event |
| --- | --- | ---: | ---: | ---: |
| JIT with internal route | Yes | 2 | 2 | 2 |
| Trimmed with internal route | Yes | 2 | 2 | 2 |
| Native AOT with internal route | No | 2 | 2 | 2 |
| Native AOT with public API only | No | 2 | No delivery | No delivery |

Ephemeral exposes no public ingress. The internal tests use the existing Ephemeral test assembly identity to inject a payment and a cancellation through the local router. They also verify cause, duplicate redelivery, rejection of an incomplete declaration, and first-step visibility after a structural If. The public consumer has no such access. These checks exercise local implementation DLLs and do not qualify a package release or distributed delivery.

All four variants used the same Release input DLLs. Their SHA-256 digests were

| Assembly | Digest |
| --- | --- |
| OrcaCore | `80976BCA889F484BFA928D126B819B0C4BFA21CE4294663D29F3B4308E2C9048` |
| OrcaCore.Core | `0D0F96C0A1F62326B2B8384D5330CEAF6A5498F7EC05AC1A37E9CD640542FC95` |
| OrcaCore.Engine.Ephemeral | `3E226C94DF039C9CAC600D15E147C42B55CB43CCDC8C5685C4AEB98D81F1CD05` |

## PostgreSQL recovery

All six Release cases in [TypedSubscriptionRecoveryTests](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface/TypedSubscriptionRecoveryTests.cs) passed against PostgreSQL 17 using Testcontainers.

- Rollover consumes a string member and then an integer member through the family and their exact descriptors. A structural If preserves the envelope for the first step. The following step sees no envelope. The original resolved filter survives two rollovers, a duplicate and a host replacement.
- An unfiltered wait retains its location across cold replacement and records `WF-WAIT-TIMEOUT` without picking a member.
- Blocking the selector allows a broadcast and a definition fanout before Init publishes membership. The broadcast excludes the workflow. Successful initialization consumes only the fanout. A failing selector leaves no registration or match.
- Two fixtures initialize the storage provider without starting pumps. One interrupts the foreground call in the selector and checks that only the start is durable. The second verifies an activation checkpoint. Replacement reevaluates only the interrupted selector. Both recover one start and consume one member.

These runs replace service providers in one process. They cover interrupted and clean foreground operations. OS termination, DAG child recovery and transport redelivery are separate checks.
