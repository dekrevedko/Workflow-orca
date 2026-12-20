# Import valid catalogue prices

**Ephemeral · [Source](CatalogImport.cs) · [All examples](../../README.md)**

A merchant imports a supplier price list. Two malformed prices should not prevent the shop from listing valid products.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world catalog-import
```

```text
catalog-import => prices 450,125, 2 rejected
```

## How it works

Each row must parse as a positive number of cents. The outcome join keeps 450 and 125 in source order and counts the rejected rows for correction.

**Try a change** — Replace N/A with 275. The next import should accept three prices and reject one.

[Host setup](../ExampleHost.cs) · The workflow runs in this process. Closing the console discards its state.
