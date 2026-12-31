# OrcaCore samples

Run commands from the repository root so the local SDK pin and central package
versions are used. Every active sample project is included in `OrcaCore.slnx`
and therefore participates in the normal build.

| Sample | Purpose | Command |
|--------|---------|---------|
| [OrcaCore.Examples](OrcaCore.Examples/README.md) | Typed ephemeral, structured execution and DAG examples. Use `--structured` or `--dag` for the additional routes. | `dotnet run --project samples\OrcaCore.Examples\OrcaCore.Examples.csproj` |
| [Real-world workflows](../docs/developers/real-world.md) | Run all 24 workflows or append a name from `--list`. | `dotnet run --project samples/OrcaCore.Examples -- --real-world` |
| [PostgreSQL jobs](OrcaCore.Examples/PostgreSql/README.md) | Choose one of 12 business transactions and batches. | `dotnet run --project samples/OrcaCore.Examples -- --postgres` |
| [Shared execution limits](../eng/qualification/ExecutionResources/README.md) | Limit 10,000 orders, replace a bank worker and verify a render licence. | Build the five standalone consumers from a local feed. |
| [Protected bank postings](OrcaCore.Examples/PostgreSql/README.md#run-protected-bank-postings) | Reconcile 64 transfers on three workers with eight verified SQL rollbacks. | `dotnet run --project samples/OrcaCore.Examples -- --protected-bank` |
| [Kubernetes companion](OrcaCore.KubernetesCompanion/README.md) | Submit a Job and correlate its completion report. | [Environment and runner](../eng/qualification/KubernetesCompanion/README.md) |
| `OrcaCore.SampleHost` | Minimal durable engine setup using the process-local development provider. | `dotnet run --project samples\OrcaCore.SampleHost\OrcaCore.SampleHost.csproj -- --environment Development` |
| `OrcaCore.Dashboard` | Browser view over process-local public BCL metrics, logs, and activities. | `dotnet run --project samples\OrcaCore.Dashboard\OrcaCore.Dashboard.csproj` |

The SampleHost uses the in-memory durable provider. Its workflow data is lost
when the process exits. The durable host logs a warning when this provider is
selected outside a `Development`, `Test`, or `Testing` environment.

See the [durable approval example](OrcaCore.SampleHost/README.md) for a typed
start, event wait, scoped resource lease and outbound dispatch. The
[Kubernetes companion qualification](../eng/qualification/KubernetesCompanion/README.md)
runs the outward-only Job example against Kubernetes and PostgreSQL.

`OrcaCore.SampleHost/BrokerAdapters` contains compile-checked MassTransit-,
Rebus-, and SNS/SQS-style application adapters. They demonstrate durable ingress
acknowledgement and outbound dispatch-result mapping while keeping broker SDKs
outside OrcaCore packages.
