# OrcaCore developer quickstart

Use the ephemeral engine for in-process workflows and the durable engine when
work must survive worker replacement. Add DAG hosting to a durable host when a
run consists of typed node workflows with explicit dependencies.
To share four database slots across many jobs, see
[execution resource limits](execution-resources.md) and the
[operator runbook](execution-resource-operations.md).
For suspected checkpoint or node-index damage, see the
[offline DAG verification and recovery guide](dag-repair.md). To find outbox rows with an
unrecognized state, see the [outbox inventory guide](outbox-inventory.md).

[Documentation site](https://dekrevedko.github.io/Workflow-orca/) · [RC1 evidence](../releases/1.0.0-rc.1/README.md) · [Support and versioning](../releases/1.0.0-rc.1/compatibility.md)

Install the published prerelease with `dotnet add package OrcaCore.Engine.Ephemeral --version 1.0.0-rc.1` in your own .NET 10 project. Keep OrcaCore packages on the same version. Stable 1.0.0 is pending.

## Run the examples

Install the .NET 10 SDK selected by [global.json](../../global.json). Run these
commands from the repository root. The examples use project references and
require no database or broker.

```powershell
dotnet run --project samples/OrcaCore.Examples
dotnet run --project samples/OrcaCore.Examples -- --structured
dotnet run --project samples/OrcaCore.Examples -- --dag
```

| Command argument | Expected application output | Source |
| --- | --- | --- |
| None | `result: 42` | [Typed ephemeral workflow](../../samples/OrcaCore.Examples/ExampleRunner.cs) |
| `--structured` | `Parallel [8, 5], one successful branch [4], one failure requires review, ForEach [30, 10, 20].` | [Structured workflows](../../samples/OrcaCore.Examples/StructuredExample.cs) |
| `--dag` | `DAG dependent output: 42` | [Typed DAG](../../samples/OrcaCore.Examples/DagExample.cs) |
| `--real-world checkout` | `Order 291 totals 1598 cents` | [Calculate an order total](../../samples/OrcaCore.Examples/RealWorld/checkout/README.md) |

The structured and DAG examples use process-local storage for their durable
workflows. The DAG example maps the first node's typed output into the second
node after the dependency succeeds, then waits for the run's terminal status
before reading the node output.

## Register and start a workflow

1. Build a typed definition. The counter uses `Workflow.Ephemeral<CounterState>`,
   initializes state from `CounterInput`, changes state via `ReplaceState`, and
   projects `CounterOutput` from the final state.
2. Call `AddOrcaCoreEphemeralEngine(options).AddWorkflow(definition)` before
   building the service provider. Resolve `IWorkflowDefinitionRegistry` and use
   `GetRequiredHandle(definition.Reference)` to select the exact definition.
3. Call `StartOrGetAsync(input, key, token)` with a key stable for the logical
   request. Replaying the same start facts returns the existing instance while
   the key is retained. An incompatible replay returns a conflict. Keep the
   result available for inspection and use `GetHandleOrThrow()` when the caller
   expects success.
4. Await `WaitForOutputAsync(token)` for the typed output. Cancelling this token
   ends the caller's wait. An application requests workflow cancellation
   explicitly through the instance handle.

Keep definition IDs stable in deployed applications. Increment the definition
version when changing authored behavior, including code inside selectors or
output projectors. For another application, install the appropriate engine
package and keep OrcaCore package versions aligned.
[Package installation](../packages.md)

For ephemeral host lifetime, shutdown, and retention, see the
[ephemeral engine guide](../ephemeral-engine-developer-guide.md). For durable
workers, callbacks, and broker delivery, see [durable workflows](durable.md).
For continuation grouping, claim leases, retries and shutdown budgets, see
[Configure a Durable worker](durable-worker.md).
These guides describe the current checkout. The
[normative source map](../normative-source-map.md) identifies the requirements.
