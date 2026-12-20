# Isolate a recalled lot

**Durable · [Source](LotRecall.cs) · [All examples](../../README.md)**

Quality control places lot 6 on hold while lot 7 can remain under observation.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world lot-recall
```

```text
lot-recall => quarantine lot-6, lot-7 Waiting
```

## How it works

The recall targets the workflow definition. The lot number determines which wait matches. The console reads the unaffected lot’s status before closing its demonstration worker.

**Try a change** — Send the recall for lot 7 and swap which handle you await. Keep the correlation key aligned with the lot number.

[Host setup](../ExampleHost.cs) · The console uses the in-memory durable provider. State lasts for this run. Use a persistent provider when workers must resume after a restart.
