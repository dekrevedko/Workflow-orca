# Allocate stock to orders

**Enterprise batch · PostgreSQL · [Business SQL](EStoreInventoryAllocation.cs) · [All examples](../../README.md)**

A warehouse needs a pick list it can fulfill without promising unavailable goods.

## Run it

Follow the [database setup](../README.md) once. From the repository root, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --postgres warehouse-jun
```

The first line reports the business result. The second gives the number of committed slices and the fresh schema name.

```text
800 picks
```

## How it works

Each request needs three units. A conditional update reserves stock, and only returned rows create picks. Two hundred requests remain unfilled.

Four slices cover 250 records each. Each slice commits its receipt with its own business changes. A retry can therefore skip work that already committed. See the [workflow and transaction](../JobStore.cs) and [worker registration](../RunJob.cs).

**Try a change** — Increase the requested units and compare how many rows qualify. Inventory and pick quantities must still reconcile.
