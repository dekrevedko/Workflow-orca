# OrcaCore examples

The default example stages a typed ephemeral workflow, resolves its exact
reference, starts it idempotently and awaits its output.

Use `--list` to see the 24 business workflows. Use `--real-world` for the whole
series or `--real-world fulfillment` for one DAG. See the [guide](../../docs/developers/real-world.md)
for expected behavior and the separate PostgreSQL jobs.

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
