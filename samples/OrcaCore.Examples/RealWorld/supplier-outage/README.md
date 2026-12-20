# Keep a partial supply promise

**Ephemeral · [Source](SupplierOutage.cs) · [All examples](../../README.md)**

A repair shop needs twelve parts. Its local supplier can deliver seven today, but a second supplier is offline.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world supplier-outage
```

```text
supplier-outage => 7 confirmed, 5 backordered, 1 offline
```

## How it works

The remote branch simulates an unavailable supplier. The outcome join counts successful quantities and failed suppliers separately, so the buyer can reserve seven parts and backorder five.

**Try a change** — Change the local limit to nine. The backorder should fall to three without losing the outage count.

[Host setup](../ExampleHost.cs) · The workflow runs in this process. Closing the console discards its state.
