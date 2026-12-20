# Restock an online return

**Small business · PostgreSQL · [Business SQL](EStoreReturnRestocking.cs) · [All examples](../../README.md)**

A shop receives two usable cups and one damaged tray. Only saleable returns should appear in available stock.

## Run it

Follow the [database setup](../README.md) once. From the repository root, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --postgres shop-return8
```

The first line reports the business result. The second gives the number of committed slices and the fresh schema name.

```text
cup=6, tray=1
```

## How it works

The job groups saleable items by product, increments stock and records the rejected tray in the damage log in one transaction.

One transaction writes the result and its receipt together. A retry can look up the receipt before applying the change again. See the [workflow and transaction](../JobStore.cs) and [worker registration](../RunJob.cs).

**Try a change** — Mark line 83 as saleable. The tray count increases to two and the damage log stays empty.
