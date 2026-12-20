# Run and adapt the examples

The examples below use source project references, not a restored release package. For released package installation use [RC1 installation](../packages.md#install-in-another-project). The [examples project](../../samples/OrcaCore.Examples/) exercises public workflow and hosting APIs in a console application. Run these commands from the repository root with the SDK selected by [global.json](../../global.json). Each command builds the project as needed. Press Ctrl+C to request cancellation.

```powershell
dotnet run --project samples\OrcaCore.Examples\OrcaCore.Examples.csproj
dotnet run --project samples\OrcaCore.Examples\OrcaCore.Examples.csproj -- --dag
dotnet run --project samples\OrcaCore.Examples\OrcaCore.Examples.csproj -- --structured
dotnet run --project samples\OrcaCore.Examples\OrcaCore.Examples.csproj -- --list
dotnet run --project samples\OrcaCore.Examples\OrcaCore.Examples.csproj -- --real-world delivery-proof
```

The `--` separates application arguments from `dotnet run` arguments. [Program.cs](../../samples/OrcaCore.Examples/Program.cs) also accepts `--real-world` alone to run all 24 console workflows.

## Start from a business problem

| Goal | Guide | Engine |
| --- | --- | --- |
| Price an order without a database | [Checkout](../../samples/OrcaCore.Examples/RealWorld/checkout/README.md) | Ephemeral |
| Respond to a port clearance message | [Customs](../../samples/OrcaCore.Examples/RealWorld/customs/README.md) | Durable |
| Combine inventory and payment decisions | [Order fulfillment](../../samples/OrcaCore.Examples/RealWorld/fulfillment/README.md) | DAG |
| Import a thousand claims in database transactions | [Claim reserves](../../samples/OrcaCore.Examples/PostgreSql/claims-jun/README.md) | Durable with PostgreSQL |

[Browse all 36 business workflows](real-world.md) · [Set up PostgreSQL](../../samples/OrcaCore.Examples/PostgreSql/README.md)

## Typed ephemeral workflow

[Run this example](../../samples/OrcaCore.Examples/Basics/typed/README.md)

The default mode in [ExampleRunner.cs](../../samples/OrcaCore.Examples/ExampleRunner.cs) initializes state from input `41`, increments it in `Then`, and maps the final snapshot to a typed output. It registers the definition with the ephemeral engine, resolves a handle by its exact reference, starts it with an idempotency key, and awaits output. Check the `result` line for `42`. The definition ID is generated for each run, so its printed value varies.

To adapt it, change the input and state transformation together, then update the output projection and expected result. Register the built definition before resolving its reference. Reuse an idempotency key only when the request should refer to the same start within that host. This example creates a fresh process and service provider each run, so repeating the command does not demonstrate cross-process deduplication or persistence.

## Durable DAG

[Run this example](../../samples/OrcaCore.Examples/Basics/dag/README.md)

The `--dag` mode in [DagExample.cs](../../samples/OrcaCore.Examples/DagExample.cs) registers a durable increment workflow and a two-node graph. The first node maps the run input `40` to `41`. The second depends on the first, maps its typed output, and produces `42`. The program checks both the terminal status and the second node's available output before printing `DAG dependent output: 42`.

To add a dependent node, declare the dependency and map its input from the predecessor's typed output. Register each node workflow before registering the graph. An output lookup is a result that must be checked for availability, rather than an unconditional output value. The durable provider here is in-memory and process-local, so this run does not prove recovery across a process restart. For a PostgreSQL-backed deployment example, see the [Kubernetes companion](../../eng/qualification/KubernetesCompanion/README.md).

## Structured execution

[Run this example](../../samples/OrcaCore.Examples/Basics/structured/README.md)

The `--structured` mode in [StructuredExample.cs](../../samples/OrcaCore.Examples/StructuredExample.cs) runs three workflows and checks their results before printing a summary.

- A fixed ephemeral parallel join applies double and increment branches to `4`, yielding `[8, 5]`.
- An ephemeral outcome join deliberately fails one branch. It retains the successful `[4]`, counts one failure, and sets `NeedsReview` through a conditional. The failure is expected in this example.
- A durable `ForEach` maps `[3, 1, 2]` to `[30, 10, 20]`. The merge preserves input order. Up to two items can be in progress at once, but their step bodies take turns.

When adapting the fan-out, keep its configured maximum item count and concurrency in mind. The example allows at most three items and uses a host limit of two concurrent execution paths. Use `WhenAllOutcomes` when the parent needs to inspect individual failures. Do not assume that the success-only join handles failures in the same way. Its durable provider is also process-local in-memory storage.

For other hosting patterns, see [OrcaCore.SampleHost](../../samples/OrcaCore.SampleHost/) and its [broker adapter examples](../../samples/OrcaCore.SampleHost/BrokerAdapters/BrokerAdapterExamples.cs). The [normative source map](../normative-source-map.md) explains how guides relate to the requirements and implementation sources.
