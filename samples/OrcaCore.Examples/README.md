# OrcaCore examples

For longer runnable scenarios, try [invoice matching and document approval](../OrcaCore.BusinessWorkflows/README.md).
The package qualification driver uses those same example files.

This console project runs one complete, typed ephemeral workflow through the
current public application surface: stage a definition, resolve its exact
reference, start it idempotently, and await its typed output.

Run from the repository root:

```powershell
dotnet run --project samples\OrcaCore.Examples\OrcaCore.Examples.csproj
```

Run the typed durable DAG example with:

```powershell
dotnet run --project samples\OrcaCore.Examples\OrcaCore.Examples.csproj -- --dag
```

It registers a durable node workflow and runs two dependent nodes; the second
maps the first node's typed output and returns 42. Its process-local in-memory
provider makes the example self-contained. For a PostgreSQL-backed Kubernetes
example, see the [companion qualification](../../eng/qualification/KubernetesCompanion/README.md).

Run `dotnet run --project samples\OrcaCore.Examples\OrcaCore.Examples.csproj -- --structured`
for fixed parallel joins, outcome inspection followed by a conditional, and a bounded durable
fan-out whose merged results retain input order. The durable example uses process-local storage.

For durable role registration, see `OrcaCore.SampleHost`. For BCL telemetry
collection in a browser, see `OrcaCore.Dashboard`.
