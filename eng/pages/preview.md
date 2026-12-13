# Install Preview.4

The latest published package baseline is **0.1.0-preview.4**. Start in an empty directory with the .NET 10 SDK.

```powershell
dotnet new console --framework net10.0
dotnet add package OrcaCore.Engine.Ephemeral --version 0.1.0-preview.4
dotnet build
```

Use the [Preview.4 example project](https://github.com/dekrevedko/Workflow-orca/tree/v0.1.0-preview.4/samples/OrcaCore.Examples) to see how the released packages fit together. Keep every OrcaCore package on the same version.

## Durable applications

For a PostgreSQL-backed host, follow the [versioned package instructions](https://github.com/dekrevedko/Workflow-orca/blob/v0.1.0-preview.4/docs/packages.md). Review the [publication record](https://github.com/dekrevedko/Workflow-orca/blob/master/docs/releases/0.1.0-preview.4/published-2026-12-05.md) for the exact package inventory.

## Moving to the candidate

Use a fresh schema for the 1.0 candidate. Fence the preview writers and preserve their store for rollback before admitting new work. See the [support boundaries](compatibility.md) and [cutover steps](https://github.com/dekrevedko/Workflow-orca/blob/master/docs/v1-acceptance-checklist.md#initial-postgresql-cutover-policy).
