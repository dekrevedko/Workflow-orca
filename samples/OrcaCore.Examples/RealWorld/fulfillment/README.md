# Decide which orders can ship

**DAG · [Source](Fulfillment.cs) · [All examples](../../README.md)**

A warehouse releases an order only when stock is available and the balance is paid.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world fulfillment
```

```text
fulfillment => ship A, hold B, hold C
```

## How it works

The inventory and payment nodes both read the order. Dispatch depends on both results. A is eligible, B still owes 700 cents and C needs more stock.

**Try a change** — Clear B’s balance. B should ship while C stays on hold.

[Host setup](../ExampleHost.cs) · The console uses the in-memory durable provider. State lasts for this run. Use a persistent provider when workers must resume after a restart.
