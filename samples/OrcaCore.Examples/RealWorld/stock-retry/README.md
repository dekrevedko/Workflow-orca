# Retry a stock reservation

**Ephemeral · [Source](StockRetry.cs) · [All examples](../../README.md)**

A store needs to reserve three of ten units despite a brief connection failure.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world stock-retry
```

```text
stock-retry => 7 units left
```

## How it works

The first attempt stages a stock change and simulates a disconnect. The retry starts from the last committed state, so the workflow subtracts three units once. An external stock service needs its own idempotency key.

**Try a change** — Increase the reservation to four and expect six remaining units.

[Host setup](../ExampleHost.cs) · The workflow runs in this process. Closing the console discards its state.
