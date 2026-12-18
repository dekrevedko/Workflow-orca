# OrcaCore for .NET 10

Run typed workflows inside your .NET application. Choose packages by the lifetime of the work.

| Workload | Packages to reference |
| --- | --- |
| Process-local coordination | `OrcaCore.Engine.Ephemeral` |
| Durable workflows with PostgreSQL 17 | `OrcaCore.Durable.Hosting` and `OrcaCore.Providers.PostgreSql` |
| Typed workflow graphs | Add `OrcaCore.Dag.Hosting` to the durable host |

Keep all OrcaCore packages at the same version. Use the in-memory provider for
development and tests. SQL Server is experimental. Durable and DAG hosts use JIT.
For ephemeral trimming and Native AOT, follow the documented recipe.

Start durable deployments with a fresh schema. Do not mix preview and stable
writers. Verify backup, recovery, access and alerts for your own deployment.

[Developer guides](https://dekrevedko.github.io/Workflow-orca/) ·
[Examples](https://github.com/dekrevedko/Workflow-orca/tree/v1.0.0/samples) ·
[Compatibility and migration](https://github.com/dekrevedko/Workflow-orca/blob/v1.0.0/docs/migration-to-1.0.md)
