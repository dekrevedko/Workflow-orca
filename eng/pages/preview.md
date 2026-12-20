# Install 1.0.0-rc.1

The published prerelease is **1.0.0-rc.1**. Stable 1.0.0 has not been released. Start in an empty directory with the .NET 10 SDK:

```powershell
dotnet new console --framework net10.0
dotnet add package OrcaCore.Engine.Ephemeral --version 1.0.0-rc.1
dotnet build
```

Keep OrcaCore packages on the same version. The [RC1 source examples](https://github.com/dekrevedko/Workflow-orca/tree/v1.0.0-rc.1/samples/OrcaCore.Examples) demonstrate typed ephemeral, structured and DAG workflows. Examples use project references; they do not verify your registry installation.

## Durable applications

Install `OrcaCore.Durable.Hosting` and `OrcaCore.Providers.PostgreSql` at `1.0.0-rc.1` for the PostgreSQL target. In-memory storage is for development and SQL Server remains experimental. See the [durable guide](durable.md), [compatibility](compatibility.md) and [operations](operations.md). Qualify your deployment's access, alert delivery, recovery and failover separately.

## Moving from a preview

Use a fresh schema, fence preview writers and preserve their store for rollback before admitting new work. A mixed-version upgrade or cross-version restore is not qualified. Follow the [migration guide](migration.md) and [cutover policy](https://github.com/dekrevedko/Workflow-orca/blob/master/docs/v1-acceptance-checklist.md#initial-postgresql-cutover-policy).

[RC1 release and package assets](https://github.com/dekrevedko/Workflow-orca/releases/tag/v1.0.0-rc.1) · [NuGet.org package](https://www.nuget.org/packages/OrcaCore.Engine.Ephemeral/1.0.0-rc.1)
